using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>
/// 8-bit asynchronous ONFI NAND master over boundary-scan pins. Each operation (command, address, read burst) is one
/// transport batch.
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public sealed class BsdlNand8Bus : INand8Bus
{
    private const int MaxTransferBytes = 1 << 14;

    private readonly BusFrames frames;
    private readonly Nand8PinMap pins;

    private BsdlNand8Bus(BusFrames frames, Nand8PinMap pins)
    {
        this.frames = frames;
        this.pins = pins;
    }

    /// <summary>Creates a bus after checking that every pin exists on the scanned device.</summary>
    public static Result<BsdlNand8Bus, JtagError> Create(
        JtagChainSession session, IReadOnlyList<ChainTap> chain, int tapIndex, Nand8PinMap pins, PinSafetyPolicy policy,
        IReadOnlyDictionary<string, bool>? holds = null)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (!pins.Validate().TryGetValue(out Nand8PinMap? valid, out JtagError? pinMapError))
            return pinMapError;
        if (!BusFrames.Create(session, chain, tapIndex, policy, holds).TryGetValue(out BusFrames? f, out JtagError? error))
            return error;
        if (f.RequirePins([valid.CeN, valid.Cle, valid.Ale, valid.WeN, valid.ReN, valid.RbN, .. valid.Io]).TryGetError(out JtagError? pinError))
            return pinError;
        return new BsdlNand8Bus(f, valid);
    }

    private Result<byte[], JtagError> Cycle(bool ce, bool cle, bool ale, bool we, bool re, byte? io)
    {
        var drives = new List<(string, PinLevel)>
        {
            (pins.CeN, BusFrames.Level(ce)),
            (pins.Cle, BusFrames.Level(cle)),
            (pins.Ale, BusFrames.Level(ale)),
            (pins.WeN, BusFrames.Level(we)),
            (pins.ReN, BusFrames.Level(re)),
        };
        for (int i = 0; i < 8; i++)
            drives.Add((pins.Io[i], io is byte b ? BusFrames.Level(((b >> i) & 1) != 0) : PinLevel.HiZ));
        return frames.Frame([.. drives]);
    }

    private static JtagError? Append(List<byte[]> list, Result<byte[], JtagError> frame)
    {
        if (!frame.TryGetValue(out byte[]? f, out JtagError? error))
            return error;
        list.Add(f);
        return null;
    }

    private async ValueTask<Result<Unit, JtagError>> RunDiscardAsync(List<byte[]> list, CancellationToken cancellationToken)
    {
        if (!(await frames.RunAsync(list, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? error))
            return Unit.Value;
        return error;
    }

    /// <inheritdoc />
    public async ValueTask<Result<bool, JtagError>> SampleReadyBusyAsync(CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.nand.rb");
        var list = new List<byte[]>();
        if (Append(list, Cycle(ce: false, cle: false, ale: false, we: true, re: true, io: null)) is { } buildError)
            return buildError;
        if (!(await frames.RunAsync(list, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;
        return snapshots[0].ReadPin(pins.RbN);
    }

    /// <inheritdoc />
    public async ValueTask<Result<Unit, JtagError>> SendCommandAsync(byte command, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.nand.cmd");
        var list = new List<byte[]>();
        JtagError?[] errors =
        [
            Append(list, Cycle(false, true, false, true, true, command)),
            Append(list, Cycle(false, true, false, false, true, command)),
            Append(list, Cycle(false, true, false, true, true, command)), // WE# rising edge latches the command
            Append(list, Cycle(false, false, false, true, true, null)),
        ];
        if (errors.FirstOrDefault(e => e is not null) is { } buildError)
            return buildError;
        return await RunDiscardAsync(list, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<Unit, JtagError>> SendAddressAsync(ReadOnlyMemory<byte> address, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.nand.addr");
        if (address.Length is < 1 or > 16)
            return new JtagError.Validation("address", "Provide 1 to 16 address cycles.");
        var list = new List<byte[]>();
        foreach (byte a in address.Span)
        {
            if (Append(list, Cycle(false, false, true, true, true, a)) is { } e1) return e1;
            if (Append(list, Cycle(false, false, true, false, true, a)) is { } e2) return e2;
            if (Append(list, Cycle(false, false, true, true, true, a)) is { } e3) return e3; // WE# rising edge latches the address
        }

        if (Append(list, Cycle(false, false, false, true, true, null)) is { } e4)
            return e4;
        return await RunDiscardAsync(list, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<byte[], JtagError>> ReadBytesAsync(int count, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.nand.read");
        if (count is < 1 or > MaxTransferBytes)
            return new JtagError.Validation("count", $"Read 1 to {MaxTransferBytes} bytes.");

        var list = new List<byte[]>();
        var samples = new List<int>();
        if (Append(list, Cycle(false, false, false, true, true, null)) is { } e0)
            return e0;
        for (int i = 0; i < count; i++)
        {
            if (Append(list, Cycle(false, false, false, true, false, null)) is { } e1) return e1; // RE# low: chip drives IO
            samples.Add(list.Count - 1);
            if (Append(list, Cycle(false, false, false, true, true, null)) is { } e2) return e2; // RE# rising edge advances the chip
        }

        if (!(await frames.RunAsync(list, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;

        byte[] data = new byte[count];
        for (int i = 0; i < count; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                if (!snapshots[samples[i]].ReadPin(pins.Io[bit]).TryGetValue(out bool level, out JtagError? readError))
                    return readError;
                if (level)
                    data[i] |= (byte)(1 << bit);
            }
        }

        return data;
    }

    /// <inheritdoc />
    public async ValueTask<Result<Unit, JtagError>> WriteBytesAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.nand.write");
        if (data.Length is < 1 or > MaxTransferBytes)
            return new JtagError.Validation("data", $"Write 1 to {MaxTransferBytes} bytes.");

        var list = new List<byte[]>((data.Length * 2) + 1);
        foreach (byte b in data.Span)
        {
            if (Append(list, Cycle(false, false, false, false, true, b)) is { } e1) return e1;
            if (Append(list, Cycle(false, false, false, true, true, b)) is { } e2) return e2; // WE# rising edge latches the data
        }

        if (Append(list, Cycle(false, false, false, true, true, null)) is { } e3)
            return e3;
        return await RunDiscardAsync(list, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<Unit, JtagError>> DeassertCeAsync(CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.nand.ce");
        var list = new List<byte[]>();
        if (Append(list, Cycle(true, false, false, true, true, null)) is { } buildError)
            return buildError;
        return await RunDiscardAsync(list, cancellationToken).ConfigureAwait(false);
    }
}
