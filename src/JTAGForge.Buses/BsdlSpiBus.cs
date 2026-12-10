using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>
/// SPI mode 0 master that bit-bangs boundary-scan pins through EXTEST. A whole transfer (chip select, clocks, data and
/// release) is compiled into one transport batch, so throughput is bound by the scan chain length, not by USB round trips.
/// <satisfies id="JF-BUS-001"/>
/// <satisfies id="JF-TAP-002"/>
/// </summary>
public sealed class BsdlSpiBus : ISpiBus
{
    private const int MaxBytesPerTransfer = 1 << 16;

    private readonly BusFrames frames;
    private readonly SpiPinMap pins;
    private readonly BsrWaveformRecorder? recorder;

    private BsdlSpiBus(BusFrames frames, SpiPinMap pins, BsrWaveformRecorder? recorder)
    {
        this.frames = frames;
        this.pins = pins;
        this.recorder = recorder;
    }

    /// <summary>Creates a bus after checking that all four pins exist on the scanned device.</summary>
    public static Result<BsdlSpiBus, JtagError> Create(
        JtagChainSession session,
        IReadOnlyList<ChainTap> chain,
        int tapIndex,
        SpiPinMap pins,
        PinSafetyPolicy policy,
        BsrWaveformRecorder? recorder = null)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (!BusFrames.Create(session, chain, tapIndex, policy).TryGetValue(out BusFrames? f, out JtagError? error))
            return error;
        if (f.RequirePins(pins.ChipSelectN, pins.Clock, pins.Mosi, pins.Miso).TryGetError(out JtagError? pinError))
            return pinError;
        return new BsdlSpiBus(f, pins, recorder);
    }

    private sealed record Step(bool CsHigh, bool Sck, bool Mosi);

    private JtagError? Add(List<byte[]> list, List<Step> steps, bool csHigh, bool sck, bool mosi)
    {
        Result<byte[], JtagError> frame = frames.Frame(
            (pins.ChipSelectN, BusFrames.Level(csHigh)), (pins.Clock, BusFrames.Level(sck)), (pins.Mosi, BusFrames.Level(mosi)));
        if (!frame.TryGetValue(out byte[]? f, out JtagError? error))
            return error;
        list.Add(f);
        steps.Add(new Step(csHigh, sck, mosi));
        return null;
    }

    private void Record(List<Step> steps, IReadOnlyList<BsrSnapshot> snapshots)
    {
        if (recorder is null)
            return;
        for (int i = 0; i < steps.Count; i++)
        {
            bool miso = snapshots[i].ReadPin(pins.Miso).TryGetValue(out bool level, out _) && level;
            recorder.AddStep(new Dictionary<string, bool>
            {
                [pins.ChipSelectN] = steps[i].CsHigh,
                [pins.Clock] = steps[i].Sck,
                [pins.Mosi] = steps[i].Mosi,
                [pins.Miso] = miso,
            });
        }
    }

    /// <inheritdoc />
    public async ValueTask<Result<bool, JtagError>> SampleMisoIdleAsync(CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.spi.idle");
        var list = new List<byte[]>();
        var steps = new List<Step>();
        if (Add(list, steps, csHigh: true, sck: false, mosi: false) is { } buildError)
            return buildError;

        if (!(await frames.RunAsync(list, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;
        Record(steps, snapshots);
        return snapshots[0].ReadPin(pins.Miso);
    }

    /// <inheritdoc />
    public async ValueTask<Result<byte[], JtagError>> TransferAsync(ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.spi.transfer");
        if (rxLength < 0 || tx.Length + rxLength == 0 || tx.Length + rxLength > MaxBytesPerTransfer)
            return new JtagError.Validation("length", $"A transfer needs 1 to {MaxBytesPerTransfer} bytes in total.");

        var list = new List<byte[]>();
        var steps = new List<Step>();
        var samples = new List<int>();

        // Select with the clock low, then 2 frames per bit: clock low with data, clock high with data (slave samples on the rising edge).
        if (Add(list, steps, csHigh: false, sck: false, mosi: false) is { } e0)
            return e0;
        int total = tx.Length + rxLength;
        for (int k = 0; k < total; k++)
        {
            byte value = k < tx.Length ? tx.Span[k] : (byte)0;
            for (int bit = 7; bit >= 0; bit--)
            {
                bool mosi = ((value >> bit) & 1) != 0;
                if (Add(list, steps, csHigh: false, sck: false, mosi) is { } e1)
                    return e1;
                if (Add(list, steps, csHigh: false, sck: true, mosi) is { } e2)
                    return e2;
                if (k >= tx.Length)
                    samples.Add(list.Count - 1);
            }
        }

        if (Add(list, steps, csHigh: true, sck: false, mosi: false) is { } e3)
            return e3;

        if (!(await frames.RunAsync(list, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;
        Record(steps, snapshots);

        byte[] rx = new byte[rxLength];
        for (int i = 0; i < samples.Count; i++)
        {
            if (!snapshots[samples[i]].ReadPin(pins.Miso).TryGetValue(out bool bit, out JtagError? readError))
                return readError;
            if (bit)
                rx[i / 8] |= (byte)(1 << (7 - (i % 8)));
        }

        return rx;
    }
}
