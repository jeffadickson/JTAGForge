using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using JTAGForge.Bsdl;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Tap;

/// <summary>One device in a declared scan chain (TDO-nearest first).</summary>
/// <param name="Name">Label used in diagnostics.</param>
/// <param name="IrWidth">Instruction register width.</param>
/// <param name="Model">BSDL model, or null for a device that is only ever placed in BYPASS.</param>
/// <param name="IdCode">Expected IDCODE (0 when unknown or absent).</param>
public sealed record class ChainTap(string Name, int IrWidth, BsdlModel? Model, uint IdCode = 0);

/// <summary>One TAP found by IDCODE/BYPASS discovery.</summary>
/// <param name="Index">Position counted from TDO.</param>
/// <param name="IdCode">IDCODE, or null for a BYPASS-only device.</param>
/// <param name="IsBypass">True when the device presented a 1-bit BYPASS register.</param>
/// <param name="MatchedEntity">Entity of the catalog BSDL whose IDCODE pattern matched, if any.</param>
/// <param name="InstructionLength">IR length from the matched BSDL, if any.</param>
public sealed record class DiscoveredDevice(int Index, uint? IdCode, bool IsBypass, string? MatchedEntity, int? InstructionLength);

/// <summary>A captured boundary-register frame with pin-level accessors.</summary>
/// <param name="Graph">Cell graph the frame belongs to.</param>
/// <param name="RawFrame">Captured frame (bit <c>i</c> is cell <c>i</c>).</param>
public sealed record class BsrSnapshot(BsdlCellGraph Graph, byte[] RawFrame)
{
    /// <summary>Reads the logic level of a pin or port.</summary>
    public Result<bool, JtagError> ReadPin(string pinOrPort) => Graph.ReadPin(RawFrame, pinOrPort);

    /// <summary>Reads every pin that has an observable cell, keyed by port name.</summary>
    public IReadOnlyDictionary<string, bool> ReadAllPins()
    {
        var levels = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (PinCellBinding pin in Graph.Pins)
        {
            BsdlCell? cell = pin.InputCell ?? pin.OutputCell;
            if (cell is not null)
                levels[pin.PortName] = BsdlCellGraph.GetBit(RawFrame, cell.Index);
        }

        return levels;
    }
}

/// <summary>
/// Chain-level operations over any batched transport: discovery, SAMPLE, safe EXTEST arming (PRELOAD before EXTEST) and
/// single-batch fence-checked EXTEST frame sequences.
/// <satisfies id="JF-TAP-001"/>
/// <satisfies id="JF-TAP-002"/>
/// <satisfies id="JF-SAFE-001"/>
/// <satisfies id="JF-SAFE-002"/>
/// <satisfies id="JF-RAIL-002"/>
/// </summary>
public sealed class JtagChainSession(IBatchedJtagTransport transport)
{
    private const int MaxFramesPerBatch = 4096;

    private sealed record Target(JtagChainSelection Selection, BsdlModel Model, BsdlCellGraph Graph);

    private readonly Dictionary<BsdlModel, BsdlCellGraph> graphs = new(ReferenceEqualityComparer.Instance as IEqualityComparer<BsdlModel>);
    private int armedTap = -1;
    private bool chainArmed;

    /// <summary>Index of the TAP currently armed for EXTEST, or -1.</summary>
    public int ArmedTap => armedTap;

    /// <summary>True when all BSDL devices in the chain are simultaneously armed in EXTEST.</summary>
    public bool IsChainArmed => chainArmed;

    /// <summary>Resets the chain and discovers devices, matching IDCODEs against <paramref name="catalog"/>.</summary>
    public async ValueTask<Result<IReadOnlyList<DiscoveredDevice>, JtagError>> DiscoverAsync(
        IReadOnlyList<BsdlModel>? catalog, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.chain.discover");
        try
        {
            var discovered = await JtagChainController.DiscoverChainAsync(transport, cancellationToken).ConfigureAwait(false);
            if (discovered.IsFailure)
                return new JtagError.TransportFault(transport.Capabilities.AdapterName, discovered.Error!.Message);

            var devices = new List<DiscoveredDevice>();
            foreach (DiscoveredTap tap in discovered.Value!)
            {
                BsdlModel? match = tap.IdCode is uint id ? catalog?.FirstOrDefault(m => m.IdCode?.Matches(id) == true) : null;
                devices.Add(new DiscoveredDevice(tap.Index, tap.IdCode, tap.IsBypass, match?.Entity,
                    match is { InstructionLength: > 0 } ? match.InstructionLength : null));
            }

            armedTap = -1;
            chainArmed = false;
            return devices;
        }
        catch (OperationCanceledException)
        {
            return new JtagError.Cancelled("Chain discovery was cancelled.");
        }
    }

    /// <summary>Loads SAMPLE on one device (neighbors in BYPASS) and captures its boundary register.</summary>
    public async ValueTask<Result<BsrSnapshot, JtagError>> SampleAsync(
        IReadOnlyList<ChainTap> chain, int tapIndex, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.sample");
        if (!Resolve(chain, tapIndex).TryGetValue(out Target? t, out JtagError? resolveError))
            return resolveError;
        if (!t.Model.TryGetOpcode("SAMPLE", out ulong sample))
            return new JtagError.Validation("instructions", $"{t.Model.Entity} has no SAMPLE instruction.");

        try
        {
            var builder = new JtagBatchBuilder(transport.CurrentState);
            builder.ShiftIr(t.Selection.TotalIrBits, t.Selection.PackInstruction(sample));
            int bits = t.Selection.PackDataBitCount(t.Model.BoundaryLength);
            JtagTdoHandle handle = builder.ShiftDr(bits, new byte[(bits + 7) / 8], captureTdo: true);

            var run = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (run.IsFailure)
                return new JtagError.TransportFault(transport.Capabilities.AdapterName, run.Error!.Message);

            armedTap = -1; // SAMPLE replaces any armed EXTEST instruction.
            chainArmed = false;
            byte[] frame = t.Selection.UnpackData(t.Model.BoundaryLength, handle.Slice(run.Value!));
            return new BsrSnapshot(t.Graph, frame);
        }
        catch (OperationCanceledException)
        {
            return new JtagError.Cancelled("Sample was cancelled.");
        }
    }

    /// <summary>
    /// Arms EXTEST safely: PRELOAD the BSDL safe frame (outputs disabled), then load EXTEST, all in one batch.
    /// </summary>
    public async ValueTask<Result<Unit, JtagError>> EnterExtestSafeAsync(
        IReadOnlyList<ChainTap> chain, int tapIndex, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.extest.arm");
        if (!Resolve(chain, tapIndex).TryGetValue(out Target? t, out JtagError? resolveError))
            return resolveError;
        if (!t.Model.TryGetOpcode("EXTEST", out ulong extest))
            return new JtagError.Validation("instructions", $"{t.Model.Entity} has no EXTEST instruction.");
        ulong preload;
        if (!t.Model.TryGetOpcode("PRELOAD", out preload) && !t.Model.TryGetOpcode("SAMPLE", out preload))
            return new JtagError.Validation("instructions", $"{t.Model.Entity} has neither PRELOAD nor SAMPLE.");

        try
        {
            var builder = new JtagBatchBuilder(transport.CurrentState);
            builder.ShiftIr(t.Selection.TotalIrBits, t.Selection.PackInstruction(preload));
            byte[] safe = t.Graph.BuildSafeBsrFrame();
            int bits = t.Selection.PackDataBitCount(t.Model.BoundaryLength);
            builder.ShiftDr(bits, t.Selection.PackData(t.Model.BoundaryLength, safe));
            builder.ShiftIr(t.Selection.TotalIrBits, t.Selection.PackInstruction(extest));

            var run = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (run.IsFailure)
                return await UnknownOutcomeAsync("extest.arm", run.Error!.Message).ConfigureAwait(false);

            armedTap = tapIndex;
            chainArmed = false;
            return Unit.Value;
        }
        catch (OperationCanceledException)
        {
            return await UnknownOutcomeAsync("extest.arm", "Arming was cancelled after the transport may have started.").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Shifts a sequence of EXTEST frames in a single transport batch. Every frame is checked against
    /// <paramref name="policy"/> before any hardware access. Returns one snapshot per frame showing the pins after that
    /// frame was applied (an extra observation scan is appended to capture the response to the last frame).
    /// </summary>
    public async ValueTask<Result<IReadOnlyList<BsrSnapshot>, JtagError>> ShiftExtestBatchAsync(
        IReadOnlyList<ChainTap> chain,
        int tapIndex,
        IReadOnlyList<byte[]> frames,
        PinSafetyPolicy policy,
        CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.extest.batch");
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(policy);
        if (!Resolve(chain, tapIndex).TryGetValue(out Target? t, out JtagError? resolveError))
            return resolveError;
        if (frames.Count is 0 or > MaxFramesPerBatch)
            return new JtagError.Validation("frames", $"Provide 1 to {MaxFramesPerBatch} frames.");

        // Validate and fence-check everything before touching hardware.
        foreach (byte[] frame in frames)
        {
            if (frame.Length < t.Graph.FrameBytes)
                return new JtagError.Validation("frames", $"Every frame must be at least {t.Graph.FrameBytes} bytes.");
            if (t.Graph.VerifyFrameSafety(frame, policy).TryGetError(out JtagError? fenceError))
                return fenceError;
        }

        if (armedTap != tapIndex)
        {
            if ((await EnterExtestSafeAsync(chain, tapIndex, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? armError))
                return armError;
        }

        try
        {
            var builder = new JtagBatchBuilder(transport.CurrentState);
            int bits = t.Selection.PackDataBitCount(t.Model.BoundaryLength);
            var handles = new List<JtagTdoHandle>(frames.Count + 1);
            foreach (byte[] frame in frames)
                handles.Add(builder.ShiftDr(bits, t.Selection.PackData(t.Model.BoundaryLength, frame), captureTdo: true));
            handles.Add(builder.ShiftDr(bits, t.Selection.PackData(t.Model.BoundaryLength, frames[^1]), captureTdo: true));

            var run = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (run.IsFailure)
                return await UnknownOutcomeAsync<IReadOnlyList<BsrSnapshot>>("extest.batch", run.Error!.Message).ConfigureAwait(false);

            var snapshots = new List<BsrSnapshot>(frames.Count);
            for (int i = 1; i <= frames.Count; i++)
                snapshots.Add(new BsrSnapshot(t.Graph, t.Selection.UnpackData(t.Model.BoundaryLength, handles[i].Slice(run.Value!))));
            return snapshots;
        }
        catch (OperationCanceledException)
        {
            return await UnknownOutcomeAsync<IReadOnlyList<BsrSnapshot>>("extest.batch", "Batch was cancelled after the transport may have started.").ConfigureAwait(false);
        }
    }

    /// <summary>Releases all pins by resetting the TAP chain (Test-Logic-Reset reloads IDCODE/BYPASS).</summary>
    public async ValueTask<Result<Unit, JtagError>> ReleaseToSafeBypassAsync(CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.release");
        try
        {
            var reset = await transport.ResetToIdleAsync(cancellationToken).ConfigureAwait(false);
            if (reset.IsFailure)
                return new JtagError.TransportFault(transport.Capabilities.AdapterName, reset.Error!.Message);
            armedTap = -1;
            chainArmed = false;
            return Unit.Value;
        }
        catch (OperationCanceledException)
        {
            return new JtagError.Cancelled("Release was cancelled.");
        }
    }

    /// <summary>
    /// Samples every BSDL-described device in <paramref name="chain"/> simultaneously in a single batch (read-only).
    /// Non-BSDL devices are placed in BYPASS.
    /// </summary>
    public async ValueTask<Result<IReadOnlyDictionary<int, BsrSnapshot>, JtagError>> SampleChainAsync(
        IReadOnlyList<ChainTap> chain, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.chain.sample");
        if (!ResolveChain(chain).TryGetValue(out List<ChainSegment>? segments, out JtagError? resolveError))
            return resolveError;

        var irSegments = new List<(int Bits, byte[] Data)>(segments.Count);
        var drSegments = new List<(int Bits, byte[] Data)>(segments.Count);
        foreach (ChainSegment seg in segments)
        {
            if (seg.Model is null)
            {
                ulong bypass = seg.Tap.IrWidth >= 64 ? ulong.MaxValue : (1UL << seg.Tap.IrWidth) - 1UL;
                irSegments.Add((seg.Tap.IrWidth, UlongToLsbBytes(bypass, seg.Tap.IrWidth)));
                drSegments.Add((1, [0]));
                continue;
            }

            if (!seg.Model.TryGetOpcode("SAMPLE", out ulong sample))
                return new JtagError.Validation("instructions", $"{seg.Model.Entity} has no SAMPLE instruction.");
            irSegments.Add((seg.Tap.IrWidth, UlongToLsbBytes(sample, seg.Tap.IrWidth)));
            drSegments.Add((seg.Model.BoundaryLength, new byte[seg.Graph!.FrameBytes]));
        }

        try
        {
            (int totalIrBits, byte[] irPacked) = PackBitSegments(irSegments);
            (int totalDrBits, byte[] drPacked) = PackBitSegments(drSegments);

            var builder = new JtagBatchBuilder(transport.CurrentState);
            builder.ShiftIr(totalIrBits, irPacked);
            JtagTdoHandle handle = builder.ShiftDr(totalDrBits, drPacked, captureTdo: true);

            var run = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (run.IsFailure)
                return new JtagError.TransportFault(transport.Capabilities.AdapterName, run.Error!.Message);

            armedTap = -1;
            chainArmed = false;
            return UnpackChainSnapshots(segments, handle.Slice(run.Value!));
        }
        catch (OperationCanceledException)
        {
            return new JtagError.Cancelled("Chain sample was cancelled.");
        }
    }

    /// <summary>
    /// Arms EXTEST simultaneously across all BSDL-described devices in <paramref name="chain"/>:
    /// PRELOAD safe frames (outputs disabled) on every device, then load EXTEST, all in one batch.
    /// </summary>
    public async ValueTask<Result<Unit, JtagError>> EnterChainExtestSafeAsync(
        IReadOnlyList<ChainTap> chain, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.chain.extest.arm");
        if (!ResolveChain(chain).TryGetValue(out List<ChainSegment>? segments, out JtagError? resolveError))
            return resolveError;

        var preloadIr = new List<(int Bits, byte[] Data)>(segments.Count);
        var extestIr = new List<(int Bits, byte[] Data)>(segments.Count);
        var safeDr = new List<(int Bits, byte[] Data)>(segments.Count);

        foreach (ChainSegment seg in segments)
        {
            if (seg.Model is null)
            {
                ulong bypass = seg.Tap.IrWidth >= 64 ? ulong.MaxValue : (1UL << seg.Tap.IrWidth) - 1UL;
                byte[] bBytes = UlongToLsbBytes(bypass, seg.Tap.IrWidth);
                preloadIr.Add((seg.Tap.IrWidth, bBytes));
                extestIr.Add((seg.Tap.IrWidth, bBytes));
                safeDr.Add((1, [0]));
                continue;
            }

            if (!seg.Model.TryGetOpcode("EXTEST", out ulong extest))
                return new JtagError.Validation("instructions", $"{seg.Model.Entity} has no EXTEST instruction.");
            ulong preload;
            if (!seg.Model.TryGetOpcode("PRELOAD", out preload) && !seg.Model.TryGetOpcode("SAMPLE", out preload))
                return new JtagError.Validation("instructions", $"{seg.Model.Entity} has neither PRELOAD nor SAMPLE.");

            preloadIr.Add((seg.Tap.IrWidth, UlongToLsbBytes(preload, seg.Tap.IrWidth)));
            extestIr.Add((seg.Tap.IrWidth, UlongToLsbBytes(extest, seg.Tap.IrWidth)));
            safeDr.Add((seg.Model.BoundaryLength, seg.Graph!.BuildSafeBsrFrame()));
        }

        try
        {
            (int totalIrBits, byte[] preloadPacked) = PackBitSegments(preloadIr);
            (_, byte[] extestPacked) = PackBitSegments(extestIr);
            (int totalDrBits, byte[] safeDrPacked) = PackBitSegments(safeDr);

            var builder = new JtagBatchBuilder(transport.CurrentState);
            builder.ShiftIr(totalIrBits, preloadPacked);
            builder.ShiftDr(totalDrBits, safeDrPacked);
            builder.ShiftIr(totalIrBits, extestPacked);

            var run = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (run.IsFailure)
                return await UnknownOutcomeAsync("chain.extest.arm", run.Error!.Message).ConfigureAwait(false);

            armedTap = -1;
            chainArmed = true;
            return Unit.Value;
        }
        catch (OperationCanceledException)
        {
            return await UnknownOutcomeAsync("chain.extest.arm", "Chain arming was cancelled after the transport may have started.").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Shifts a sequence of multi-device EXTEST frames in a single transport batch.
    /// Every device frame in every step is checked against <paramref name="policies"/> before any hardware access.
    /// </summary>
    public async ValueTask<Result<IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>, JtagError>> ShiftChainExtestBatchAsync(
        IReadOnlyList<ChainTap> chain,
        IReadOnlyList<IReadOnlyDictionary<int, byte[]>> framesPerStep,
        IReadOnlyDictionary<int, PinSafetyPolicy> policies,
        CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("jtag.chain.extest.batch");
        ArgumentNullException.ThrowIfNull(framesPerStep);
        ArgumentNullException.ThrowIfNull(policies);
        if (!ResolveChain(chain).TryGetValue(out List<ChainSegment>? segments, out JtagError? resolveError))
            return resolveError;
        if (framesPerStep.Count is 0 or > MaxFramesPerBatch)
            return new JtagError.Validation("frames", $"Provide 1 to {MaxFramesPerBatch} chain steps.");

        var packedSteps = new List<(int TotalBits, byte[] Data)>(framesPerStep.Count);
        foreach (IReadOnlyDictionary<int, byte[]> step in framesPerStep)
        {
            var drSegments = new List<(int Bits, byte[] Data)>(segments.Count);
            foreach (ChainSegment seg in segments)
            {
                if (seg.Model is null)
                {
                    drSegments.Add((1, [0]));
                    continue;
                }

                byte[] frame = step.TryGetValue(seg.Index, out byte[]? supplied)
                    ? supplied
                    : seg.Graph!.BuildSafeBsrFrame();
                if (frame.Length < seg.Graph!.FrameBytes)
                    return new JtagError.Validation("frames", $"Frame for tap {seg.Index} ({seg.Tap.Name}) must be at least {seg.Graph.FrameBytes} bytes.");

                PinSafetyPolicy policy = policies.TryGetValue(seg.Index, out PinSafetyPolicy? p) ? p : PinSafetyPolicy.Empty;
                if (seg.Graph.VerifyFrameSafety(frame, policy).TryGetError(out JtagError? fenceError))
                    return fenceError;

                drSegments.Add((seg.Model.BoundaryLength, frame));
            }

            packedSteps.Add(PackBitSegments(drSegments));
        }

        if (!chainArmed)
        {
            if ((await EnterChainExtestSafeAsync(chain, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? armError))
                return armError;
        }

        try
        {
            var builder = new JtagBatchBuilder(transport.CurrentState);
            var handles = new List<JtagTdoHandle>(packedSteps.Count + 1);
            foreach ((int totalBits, byte[] data) in packedSteps)
                handles.Add(builder.ShiftDr(totalBits, data, captureTdo: true));
            (int lastBits, byte[] lastData) = packedSteps[^1];
            handles.Add(builder.ShiftDr(lastBits, lastData, captureTdo: true));

            var run = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (run.IsFailure)
                return await UnknownOutcomeAsync<IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>>("chain.extest.batch", run.Error!.Message).ConfigureAwait(false);

            var snapshots = new List<IReadOnlyDictionary<int, BsrSnapshot>>(packedSteps.Count);
            for (int i = 1; i <= packedSteps.Count; i++)
                snapshots.Add(UnpackChainSnapshots(segments, handles[i].Slice(run.Value!)));
            return snapshots;
        }
        catch (OperationCanceledException)
        {
            return await UnknownOutcomeAsync<IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>>("chain.extest.batch", "Chain batch was cancelled after the transport may have started.").ConfigureAwait(false);
        }
    }

    private sealed record ChainSegment(int Index, ChainTap Tap, BsdlModel? Model, BsdlCellGraph? Graph, int DrOffset, int DrLength);

    private Result<List<ChainSegment>, JtagError> ResolveChain(IReadOnlyList<ChainTap> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count is < 1 or > 16)
            return new JtagError.Validation("chain", "A chain must declare 1 to 16 devices.");

        var segments = new List<ChainSegment>(chain.Count);
        int offset = 0;
        bool anyModel = false;
        for (int i = 0; i < chain.Count; i++)
        {
            ChainTap tap = chain[i];
            if (tap.IrWidth is < 2 or > 64)
                return new JtagError.Validation("chain", $"Tap {i} ({tap.Name}) IR width must be in 2..64.");

            if (tap.Model is { } model)
            {
                anyModel = true;
                if (!graphs.TryGetValue(model, out BsdlCellGraph? graph))
                {
                    graph = new BsdlCellGraph(model);
                    graphs[model] = graph;
                }

                segments.Add(new ChainSegment(i, tap, model, graph, offset, model.BoundaryLength));
                offset += model.BoundaryLength;
            }
            else
            {
                segments.Add(new ChainSegment(i, tap, null, null, offset, 1));
                offset += 1;
            }
        }

        if (!anyModel)
            return new JtagError.Validation("chain", "Chain must contain at least one device with a BSDL model.");

        return segments;
    }

    private static IReadOnlyDictionary<int, BsrSnapshot> UnpackChainSnapshots(List<ChainSegment> segments, ReadOnlySpan<byte> combinedTdo)
    {
        var result = new Dictionary<int, BsrSnapshot>(segments.Count);
        foreach (ChainSegment seg in segments)
        {
            if (seg.Model is null || seg.Graph is null)
                continue;
            byte[] slice = UnpackBitSegment(combinedTdo, seg.DrOffset, seg.DrLength);
            result[seg.Index] = new BsrSnapshot(seg.Graph, slice);
        }

        return result;
    }

    private static byte[] UlongToLsbBytes(ulong value, int bitCount)
    {
        byte[] bytes = new byte[(bitCount + 7) / 8];
        for (int b = 0; b < bitCount; b++)
        {
            if (((value >> b) & 1UL) != 0)
                bytes[b >> 3] |= (byte)(1 << (b & 7));
        }

        return bytes;
    }

    private static (int TotalBits, byte[] Data) PackBitSegments(IReadOnlyList<(int Bits, byte[] Data)> segments)
    {
        int totalBits = 0;
        foreach ((int bits, _) in segments)
            totalBits += bits;

        byte[] packed = new byte[(totalBits + 7) / 8];
        int cursor = 0;
        foreach ((int bits, byte[] data) in segments)
        {
            for (int i = 0; i < bits; i++)
            {
                if (BsdlCellGraph.GetBit(data, i))
                    BsdlCellGraph.SetBit(packed, cursor, true);
                cursor++;
            }
        }

        return (totalBits, packed);
    }

    private static byte[] UnpackBitSegment(ReadOnlySpan<byte> source, int bitOffset, int bitLength)
    {
        byte[] output = new byte[(bitLength + 7) / 8];
        for (int i = 0; i < bitLength; i++)
        {
            if (BsdlCellGraph.GetBit(source, bitOffset + i))
                BsdlCellGraph.SetBit(output, i, true);
        }

        return output;
    }

    private async ValueTask<JtagError> UnknownOutcomeAsync(string operation, string detail)
    {
        // The transport may or may not have applied the write: try to reach a safe state, then report the unknown outcome.
        armedTap = -1;
        chainArmed = false;
        bool confirmed;
        try
        {
            var reset = await transport.ResetToIdleAsync(CancellationToken.None).ConfigureAwait(false);
            confirmed = reset.IsSuccess;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            confirmed = false;
        }

        var report = new RecoveryReport(
            operation,
            transport.Capabilities.AdapterName,
            SafeStateAttempted: true,
            SafeStateConfirmed: confirmed,
            Guidance: "Pin outputs may have changed. Do not replay automatically: re-scan the chain, sample the pins and reconcile before retrying.");
        return new JtagError.OutcomeUnknown(report, $"{operation} outcome unknown: {detail}");
    }

    private async ValueTask<Result<T, JtagError>> UnknownOutcomeAsync<T>(string operation, string detail) =>
        await UnknownOutcomeAsync(operation, detail).ConfigureAwait(false);

    private Result<Target, JtagError> Resolve(IReadOnlyList<ChainTap> chain, int tapIndex)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count is < 1 or > 16)
            return new JtagError.Validation("chain", "A chain must declare 1 to 16 devices.");
        if (tapIndex < 0 || tapIndex >= chain.Count)
            return new JtagError.Validation("tapIndex", $"Tap index {tapIndex} is outside 0..{chain.Count - 1}.");
        if (chain[tapIndex].Model is not { } model)
            return new JtagError.Validation("chain", $"Device '{chain[tapIndex].Name}' has no BSDL model.");

        JtagChainSelection selection;
        try
        {
            selection = new JtagChainSelection(
                [.. chain.Select(c => new JtagChainDevice(c.IdCode, c.IrWidth, c.Name))], tapIndex);
        }
        catch (ArgumentException ex)
        {
            return new JtagError.Validation("chain", ex.Message);
        }

        if (!graphs.TryGetValue(model, out BsdlCellGraph? graph))
        {
            graph = new BsdlCellGraph(model);
            graphs[model] = graph;
        }

        return new Target(selection, model, graph);
    }
}
