using System.Reflection;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using JTAGForge.Bsdl;
using RailwayForge;
using CmdBatch = FpgaLoader.Abstractions.Commands.CommandResult<FpgaLoader.Abstractions.Transports.JtagBatchResult>;
using CmdError = FpgaLoader.Abstractions.Commands.CommandError;
using CmdUint = FpgaLoader.Abstractions.Commands.CommandResult<uint>;
using CmdUnit = FpgaLoader.Abstractions.Commands.CommandResult<FpgaLoader.Abstractions.Commands.Unit>;

namespace JTAGForge.Tap;

/// <summary>
/// Bit-accurate behavioral IEEE 1149.1 boundary-scan chain simulator: real TAP state machine, IR/DR scans through
/// BYPASS neighbors, IDCODE, SAMPLE/PRELOAD/EXTEST and a live boundary-scan register with loopback wiring and fault injection.
/// <satisfies id="JF-TAP-001"/>
/// <satisfies id="JF-TAP-002"/>
/// <satisfies id="JF-SIM-001"/>
/// </summary>
public sealed class BoundaryScanSimulatedTransport : IBatchedJtagTransport
{
    private sealed record Loopback(SimulatedBsdlTap OutTap, PinCellBinding OutPin, SimulatedBsdlTap InTap, PinCellBinding InPin);

    private readonly List<SimulatedBsdlTap> taps;
    private readonly List<Loopback> loopbacks = [];
    private readonly List<bool> shiftReg = [];
    private int[] drSegmentLengths = [];
    private int batchCount;

    /// <summary>Creates a chain; <paramref name="tapsTdoFirst"/> lists devices from the one nearest TDO to the one nearest TDI.</summary>
    public BoundaryScanSimulatedTransport(IEnumerable<SimulatedBsdlTap> tapsTdoFirst)
    {
        taps = [.. tapsTdoFirst];
        if (taps.Count is < 1 or > 16)
            throw new ArgumentException("A simulated chain needs 1 to 16 devices.", nameof(tapsTdoFirst));
    }

    /// <summary>Devices from TDO-nearest to TDI-nearest.</summary>
    public IReadOnlyList<SimulatedBsdlTap> Taps => taps;

    /// <summary>Number of <see cref="ExecuteBatchAsync"/> calls received.</summary>
    public int BatchCount => batchCount;

    /// <summary>If set, the Nth batch fails with a transport fault (fault injection).</summary>
    public int? FailOnBatchNumber { get; set; }

    /// <summary>Optional resolver for input levels not covered by forced inputs or loopbacks; return null for default (low).</summary>
    public Func<SimulatedBsdlTap, string, bool?>? ExternalInputResolver { get; set; }

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; } = new(
        "simulated-boundary-scan", "simulated", true, false, false, true, 1_000, 50_000_000, QualificationLevel.Simulated);

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    /// <summary>Loads the embedded bench BSDL (a hand-written GW2A-like model, not a vendor file).</summary>
    public static BsdlModel LoadBenchModel()
    {
        Assembly asm = typeof(BoundaryScanSimulatedTransport).Assembly;
        using Stream stream = asm.GetManifestResourceStream("gw2a_18_pg256_bench.bsd")
            ?? throw new InvalidOperationException("Embedded bench BSDL is missing.");
        using var reader = new StreamReader(stream);
        Result<BsdlModel, JtagError> parsed = BsdlParser.Parse(reader.ReadToEnd());
        return parsed.TryGetValue(out BsdlModel? model, out JtagError? error)
            ? model
            : throw new InvalidOperationException($"Embedded bench BSDL is invalid: {error.Message}");
    }

    /// <summary>Single-device Tang Primer 20K-like bench with a LOOP_A to LOOP_B loopback.</summary>
    public static BoundaryScanSimulatedTransport CreateTangPrimer20kBench()
    {
        BsdlModel model = LoadBenchModel();
        var tap = new SimulatedBsdlTap("U1", 8, model, 0x0000081Bu);
        var transport = new BoundaryScanSimulatedTransport([tap]);
        transport.ConnectLoopback(tap, "LOOP_A", tap, "LOOP_B");
        return transport;
    }

    /// <summary>Loads the embedded clean-room Tang Primer 20K Dock simulated bench BSDL (not a vendor file).</summary>
    public static BsdlModel LoadTangPrimer20kDockBenchModel()
    {
        Assembly asm = typeof(BoundaryScanSimulatedTransport).Assembly;
        using Stream stream = asm.GetManifestResourceStream("tang_primer_20k_dock_bench.bsd")
            ?? throw new InvalidOperationException("Embedded Tang Primer 20K Dock bench BSDL is missing.");
        using var reader = new StreamReader(stream);
        Result<BsdlModel, JtagError> parsed = BsdlParser.Parse(reader.ReadToEnd());
        return parsed.TryGetValue(out BsdlModel? model, out JtagError? error)
            ? model
            : throw new InvalidOperationException($"Embedded Tang Primer 20K Dock bench BSDL is invalid: {error.Message}");
    }

    /// <summary>Simulated Tang Primer 20K Dock bench with 6 active-low LEDs (L16..C13), 5 pulled-up buttons, and forbidden CLK27 (H11).</summary>
    public static BoundaryScanSimulatedTransport CreateTangPrimer20kDockBench()
    {
        BsdlModel model = LoadTangPrimer20kDockBenchModel();
        var tap = new SimulatedBsdlTap("U1", 8, model, 0x0000081Bu);
        var transport = new BoundaryScanSimulatedTransport([tap]);
        transport.ExternalInputResolver = (t, port) =>
        {
            if (t.DrivenLevel(port) is bool driven)
                return driven;
            // Active-low buttons and LEDs pull high when released on the Dock.
            return port.StartsWith("BTN", StringComparison.OrdinalIgnoreCase)
                || port.StartsWith("LED", StringComparison.OrdinalIgnoreCase);
        };
        return transport;
    }

    /// <summary>Wires an output pin of one device to an input pin of another (or the same) device.</summary>
    public void ConnectLoopback(SimulatedBsdlTap outTap, string outPinOrPort, SimulatedBsdlTap inTap, string inPinOrPort)
    {
        ArgumentNullException.ThrowIfNull(outTap);
        ArgumentNullException.ThrowIfNull(inTap);
        if (outTap.Graph is null || !outTap.Graph.TryGetPin(outPinOrPort, out PinCellBinding? outPin))
            throw new ArgumentException($"Unknown pin '{outPinOrPort}' on {outTap.Name}.", nameof(outPinOrPort));
        if (inTap.Graph is null || !inTap.Graph.TryGetPin(inPinOrPort, out PinCellBinding? inPin))
            throw new ArgumentException($"Unknown pin '{inPinOrPort}' on {inTap.Name}.", nameof(inPinOrPort));
        loopbacks.Add(new Loopback(outTap, outPin, inTap, inPin));
    }

    /// <inheritdoc />
    public ValueTask<CmdUint> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(CmdUint.Ok(Math.Clamp(requestedHz, 1_000u, 50_000_000u)));
    }

    /// <inheritdoc />
    public ValueTask<CmdUnit> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (SimulatedBsdlTap tap in taps)
            tap.Reset();
        CurrentState = TapState.RunTestIdle;
        return ValueTask.FromResult(CmdUnit.Ok(FpgaLoader.Abstractions.Commands.Unit.Value));
    }

    /// <inheritdoc />
    public ValueTask<CmdBatch> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        batchCount++;
        if (FailOnBatchNumber == batchCount)
            return ValueTask.FromResult(CmdBatch.Fail(CmdError.Execution("simulated_transport_fault", "Injected JTAG batch failure.")));

        byte[] tdoOut = new byte[batch.ExpectedTdoBufferLength];
        ReadOnlySpan<byte> buf = batch.TdiAndTmsBuffer.Span;

        foreach (JtagOp op in batch.Ops)
        {
            switch (op.Kind)
            {
                case JtagOpKind.StateMove:
                    for (int b = 0; b < op.BitCount; b++)
                        Step(((buf[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0);
                    break;

                case JtagOpKind.ShiftBits:
                    if (CurrentState is not (TapState.ShiftDr or TapState.ShiftIr))
                        return ValueTask.FromResult(CmdBatch.Fail(CmdError.Execution("simulated_bad_state",
                            $"ShiftBits issued in {CurrentState}; expected a Shift state.")));
                    for (int b = 0; b < op.BitCount; b++)
                    {
                        bool tdi = ((buf[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                        bool tdo = ShiftOne(tdi);
                        if (op.CaptureTdo && tdo)
                            tdoOut[op.TdoOffset + (b >> 3)] |= (byte)(1 << (b & 7));
                    }

                    if (op.ExitShiftOnLastBit)
                        Step(true);
                    break;

                case JtagOpKind.IdleClocks:
                case JtagOpKind.DelayMicroseconds:
                    break;
            }
        }

        return ValueTask.FromResult(CmdBatch.Ok(new JtagBatchResult(tdoOut)));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private bool ShiftOne(bool tdi)
    {
        bool tdo = shiftReg.Count > 0 ? shiftReg[0] : true;
        if (shiftReg.Count > 0)
            shiftReg.RemoveAt(0);
        shiftReg.Add(tdi);
        return tdo;
    }

    private void Step(bool tms)
    {
        CurrentState = TapFsm.NextState(CurrentState, tms);
        switch (CurrentState)
        {
            case TapState.TestLogicReset:
                foreach (SimulatedBsdlTap tap in taps)
                    tap.Reset();
                break;

            case TapState.CaptureIr:
                shiftReg.Clear();
                foreach (SimulatedBsdlTap tap in taps)
                    tap.CaptureIr(shiftReg);
                break;

            case TapState.CaptureDr:
                shiftReg.Clear();
                drSegmentLengths = new int[taps.Count];
                for (int i = 0; i < taps.Count; i++)
                {
                    int before = shiftReg.Count;
                    taps[i].CaptureDr(shiftReg, ResolveInput);
                    drSegmentLengths[i] = shiftReg.Count - before;
                }

                break;

            case TapState.UpdateIr:
            {
                int pos = 0;
                foreach (SimulatedBsdlTap tap in taps)
                {
                    ulong value = 0;
                    for (int b = 0; b < tap.IrWidth && pos < shiftReg.Count; b++, pos++)
                    {
                        if (shiftReg[pos])
                            value |= 1UL << b;
                    }

                    tap.LoadInstruction(value);
                }

                break;
            }

            case TapState.UpdateDr:
            {
                int pos = 0;
                for (int i = 0; i < taps.Count && i < drSegmentLengths.Length; i++)
                {
                    int len = drSegmentLengths[i];
                    int available = Math.Max(0, Math.Min(len, shiftReg.Count - pos));
                    taps[i].UpdateDr(shiftReg.GetRange(pos, available));
                    pos += len;
                }

                break;
            }
        }
    }

    private bool ResolveInput(SimulatedBsdlTap tap, string port)
    {
        if (tap.TryGetExternalInput(port, out bool forced))
            return forced;

        if (tap.Graph is not null && tap.Graph.TryGetPin(port, out PinCellBinding? binding))
        {
            foreach (Loopback loop in loopbacks)
            {
                if (ReferenceEquals(loop.InTap, tap) && ReferenceEquals(loop.InPin, binding))
                    return loop.OutTap.DrivenLevel(loop.OutPin.PortName) ?? false;
            }
        }

        return ExternalInputResolver?.Invoke(tap, port) ?? false;
    }
}
