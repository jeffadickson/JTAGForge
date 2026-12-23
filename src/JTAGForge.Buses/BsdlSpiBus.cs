using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>
/// SPI master (Modes 0–3, 4-wire or 3-wire receive-only when <see cref="SpiPinMap.Mosi"/> is null) that bit-bangs
/// boundary-scan pins through EXTEST. A whole transfer (chip select, clocks, data and release) is compiled into one
/// transport batch, so throughput is bound by the scan chain length, not by USB round trips.
/// <satisfies id="JF-BUS-001"/>
/// <satisfies id="JF-TAP-002"/>
/// </summary>
public sealed class BsdlSpiBus : ISpiBus
{
    private const int MaxBytesPerTransfer = 1 << 16;

    private readonly BusFrames frames;
    private readonly SpiPinMap pins;
    private readonly bool hasMosi;
    private readonly bool cpol;
    private readonly bool cpha;
    private readonly BsrWaveformRecorder? recorder;

    private BsdlSpiBus(BusFrames frames, SpiPinMap pins, BsrWaveformRecorder? recorder)
    {
        this.frames = frames;
        this.pins = pins;
        hasMosi = !string.IsNullOrWhiteSpace(pins.Mosi);
        cpol = pins.Mode is SpiMode.Mode2 or SpiMode.Mode3;
        cpha = pins.Mode is SpiMode.Mode1 or SpiMode.Mode3;
        this.recorder = recorder;
    }

    /// <summary>Creates a bus after checking that all configured pins exist on the scanned device.</summary>
    public static Result<BsdlSpiBus, JtagError> Create(
        JtagChainSession session,
        IReadOnlyList<ChainTap> chain,
        int tapIndex,
        SpiPinMap pins,
        PinSafetyPolicy policy,
        BsrWaveformRecorder? recorder = null,
        IReadOnlyDictionary<string, bool>? holds = null)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (!BusFrames.Create(session, chain, tapIndex, policy, holds).TryGetValue(out BusFrames? f, out JtagError? error))
            return error;

        string[] required = string.IsNullOrWhiteSpace(pins.Mosi)
            ? [pins.ChipSelectN, pins.Clock, pins.Miso]
            : [pins.ChipSelectN, pins.Clock, pins.Mosi, pins.Miso];
        if (f.RequirePins(required).TryGetError(out JtagError? pinError))
            return pinError;
        return new BsdlSpiBus(f, pins, recorder);
    }

    private sealed record Step(bool CsHigh, bool Sck, bool Mosi);

    private JtagError? Add(List<byte[]> list, List<Step> steps, bool csHigh, bool sck, bool mosi)
    {
        Result<byte[], JtagError> frame = hasMosi
            ? frames.Frame((pins.ChipSelectN, BusFrames.Level(csHigh)), (pins.Clock, BusFrames.Level(sck)), (pins.Mosi!, BusFrames.Level(mosi)))
            : frames.Frame((pins.ChipSelectN, BusFrames.Level(csHigh)), (pins.Clock, BusFrames.Level(sck)));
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
            var dict = new Dictionary<string, bool>
            {
                [pins.ChipSelectN] = steps[i].CsHigh,
                [pins.Clock] = steps[i].Sck,
                [pins.Miso] = miso,
            };
            if (hasMosi)
                dict[pins.Mosi!] = steps[i].Mosi;
            recorder.AddStep(dict);
        }
    }

    /// <inheritdoc />
    public async ValueTask<Result<bool, JtagError>> SampleMisoIdleAsync(CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.spi.idle");
        var list = new List<byte[]>();
        var steps = new List<Step>();
        if (Add(list, steps, csHigh: true, sck: cpol, mosi: false) is { } buildError)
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
        if (tx.Length > 0 && !hasMosi)
            return new JtagError.Validation("mosi", "Cannot transmit MOSI bytes on a 3-wire SPI bus with no MOSI pin.");

        var list = new List<byte[]>();
        var steps = new List<Step>();
        var samples = new List<int>();

        // Assert CS# with clock in idle polarity (cpol).
        if (Add(list, steps, csHigh: false, sck: cpol, mosi: false) is { } e0)
            return e0;

        int total = tx.Length + rxLength;
        for (int k = 0; k < total; k++)
        {
            byte value = k < tx.Length ? tx.Span[k] : (byte)0;
            for (int bit = 7; bit >= 0; bit--)
            {
                bool mosi = ((value >> bit) & 1) != 0;
                if (!cpha)
                {
                    // Mode 0 / Mode 2: present MOSI at idle clock, then toggle to active edge and sample MISO.
                    if (Add(list, steps, csHigh: false, sck: cpol, mosi) is { } e1)
                        return e1;
                    if (Add(list, steps, csHigh: false, sck: !cpol, mosi) is { } e2)
                        return e2;
                }
                else
                {
                    // Mode 1 / Mode 3: leading edge shifts out data (slave updates MISO), trailing edge samples MISO.
                    if (Add(list, steps, csHigh: false, sck: !cpol, mosi) is { } e1)
                        return e1;
                    if (Add(list, steps, csHigh: false, sck: cpol, mosi) is { } e2)
                        return e2;
                }

                if (k >= tx.Length)
                    samples.Add(list.Count - 1);
            }
        }

        if (Add(list, steps, csHigh: true, sck: cpol, mosi: false) is { } e3)
            return e3;

        if (!(await frames.RunAsync(list, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;
        Record(steps, snapshots);

        byte[] rx = new byte[rxLength];
        for (int i = 0; i < samples.Count; i++)
        {
            if (!snapshots[samples[i]].ReadPin(pins.Miso).TryGetValue(out bool level, out JtagError? readError))
                return readError;
            if (level)
                rx[i / 8] |= (byte)(1 << (7 - (i % 8)));
        }

        return rx;
    }
}
