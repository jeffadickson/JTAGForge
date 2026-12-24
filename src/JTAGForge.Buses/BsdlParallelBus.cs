using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>Pins of an asynchronous parallel memory (SRAM, FRAM or MRAM).</summary>
/// <param name="CeN">Chip enable, active low.</param>
/// <param name="OeN">Output enable, active low.</param>
/// <param name="WeN">Write enable, active low.</param>
/// <param name="Address">Address pins, A0 first.</param>
/// <param name="Data">Data pins, D0 first: 8 or 16.</param>
public sealed record class ParallelPinMap(string CeN, string OeN, string WeN, IReadOnlyList<string> Address, IReadOnlyList<string> Data);

/// <summary>One word to write.</summary>
/// <param name="Address">Word address.</param>
/// <param name="Data">Data, D0 in bit 0.</param>
public readonly record struct ParallelWord(uint Address, uint Data);

/// <summary>
/// Asynchronous parallel memory bus. Addresses count words, not bytes.
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public interface IParallelBus
{
    /// <summary>Number of address pins.</summary>
    int AddressBits { get; }

    /// <summary>Number of data pins.</summary>
    int DataBits { get; }

    /// <summary>
    /// With the chip deselected, drives every line with walking ones and zeros and reads the pads back. Describes each line
    /// that does not follow; an empty list means no line is stuck or shorted to another. Opens cannot be seen this way.
    /// </summary>
    ValueTask<Result<IReadOnlyList<string>, JtagError>> FindLineFaultsAsync(CancellationToken cancellationToken);

    /// <summary>Reads one word per address.</summary>
    ValueTask<Result<uint[], JtagError>> ReadAsync(IReadOnlyList<uint> addresses, CancellationToken cancellationToken);

    /// <summary>Writes words in order.</summary>
    ValueTask<Result<Unit, JtagError>> WriteAsync(IReadOnlyList<ParallelWord> words, CancellationToken cancellationToken);
}

/// <summary>
/// Bit-bangs a parallel memory through EXTEST. Chip enable is released between accesses because FRAM latches its address when
/// chip enable falls; SRAM and MRAM accept the same sequence.
/// <satisfies id="JF-BUS-001"/>
/// <satisfies id="JF-DEV-005"/>
/// </summary>
public sealed class BsdlParallelBus : IParallelBus
{
    private readonly BusFrames frames;
    private readonly ParallelPinMap pins;

    private BsdlParallelBus(BusFrames frames, ParallelPinMap pins)
    {
        this.frames = frames;
        this.pins = pins;
    }

    /// <inheritdoc />
    public int AddressBits => pins.Address.Count;

    /// <inheritdoc />
    public int DataBits => pins.Data.Count;

    /// <summary>Creates a bus after checking that every pin exists on the scanned device.</summary>
    public static Result<BsdlParallelBus, JtagError> Create(
        JtagChainSession session, IReadOnlyList<ChainTap> chain, int tapIndex, ParallelPinMap pins, PinSafetyPolicy policy,
        IReadOnlyDictionary<string, bool>? holds = null)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (pins.Data.Count is not (8 or 16) || pins.Address.Count is < 1 or > 24)
            return new JtagError.Validation("pins", "A parallel memory needs 8 or 16 data pins and 1 to 24 address pins.");
        if (!BusFrames.Create(session, chain, tapIndex, policy, holds).TryGetValue(out BusFrames? f, out JtagError? error))
            return error;
        if (f.RequirePins([pins.CeN, pins.OeN, pins.WeN, .. pins.Address, .. pins.Data]).TryGetError(out JtagError? pinError))
            return pinError;
        return new BsdlParallelBus(f, pins);
    }

    /// <summary>One frame. Null <paramref name="data"/> releases the data pins.</summary>
    private Result<byte[], JtagError> Frame(bool ce, bool oe, bool we, uint address, uint? data)
    {
        var levels = new List<(string, PinLevel)>(3 + AddressBits + DataBits)
        {
            (pins.CeN, BusFrames.Level(!ce)), (pins.OeN, BusFrames.Level(!oe)), (pins.WeN, BusFrames.Level(!we)),
        };
        for (int i = 0; i < AddressBits; i++)
            levels.Add((pins.Address[i], BusFrames.Level(((address >> i) & 1) != 0)));
        for (int i = 0; i < DataBits; i++)
            levels.Add((pins.Data[i], data is uint d ? BusFrames.Level(((d >> i) & 1) != 0) : PinLevel.HiZ));
        return frames.Frame([.. levels]);
    }

    /// <summary>Builds the frames for a list of steps and runs them.</summary>
    private async ValueTask<Result<IReadOnlyList<BsrSnapshot>, JtagError>> RunAsync(
        IEnumerable<(bool Ce, bool Oe, bool We, uint Address, uint? Data)> steps, CancellationToken ct)
    {
        var list = new List<byte[]>();
        foreach ((bool ce, bool oe, bool we, uint address, uint? data) in steps)
        {
            if (!Frame(ce, oe, we, address, data).TryGetValue(out byte[]? frame, out JtagError? error))
                return error;
            list.Add(frame);
        }

        return await frames.RunAsync(list, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<IReadOnlyList<string>, JtagError>> FindLineFaultsAsync(CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.parallel.lines");
        string[] lines = [.. pins.Address, .. pins.Data];
        ulong all = (1UL << lines.Length) - 1;
        ulong[] patterns = [0, all, .. Enumerable.Range(0, lines.Length).SelectMany(i => new[] { 1UL << i, all & ~(1UL << i) })];
        if (!(await RunAsync(patterns.Select(p => (false, false, false, (uint)(p & ((1UL << AddressBits) - 1)), (uint?)(p >> AddressBits))), cancellationToken).ConfigureAwait(false))
            .TryGetValue(out IReadOnlyList<BsrSnapshot>? seen, out JtagError? error))
            return error;

        var faults = new List<string>();
        foreach ((string name, string pin) in new[] { ("chip enable", pins.CeN), ("output enable", pins.OeN), ("write enable", pins.WeN) })
        {
            foreach (BsrSnapshot s in seen)
            {
                if (!s.ReadPin(pin).TryGetValue(out bool high, out JtagError? readError))
                    return readError;
                if (!high)
                {
                    faults.Add($"{name} {pin} reads low while driven high");
                    break;
                }
            }
        }

        for (int i = 0; i < lines.Length; i++)
        {
            int wrong = 0;
            bool failsAlone = false; // Wrong even when every line has the same level, so not a short between these lines.
            for (int p = 0; p < patterns.Length; p++)
            {
                if (!seen[p].ReadPin(lines[i]).TryGetValue(out bool high, out JtagError? readError))
                    return readError;
                if (high != (((patterns[p] >> i) & 1) != 0))
                {
                    wrong++;
                    failsAlone |= p < 2;
                }
            }

            if (wrong > 0)
                faults.Add($"{(i < AddressBits ? $"A{i}" : $"D{i - AddressBits}")} {lines[i]} is {(failsAlone ? "stuck" : "shorted to another line")}");
        }

        return faults;
    }

    /// <inheritdoc />
    public async ValueTask<Result<uint[], JtagError>> ReadAsync(IReadOnlyList<uint> addresses, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        using var stage = Log.Stage("bus.parallel.read");
        var steps = addresses.SelectMany(a => new[] { (false, false, false, a, (uint?)null), (true, true, false, a, null), (false, false, false, a, null) });
        if (!(await RunAsync(steps, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? seen, out JtagError? error))
            return error;

        uint[] words = new uint[addresses.Count];
        for (int i = 0; i < words.Length; i++)
        {
            for (int bit = 0; bit < DataBits; bit++)
            {
                if (!seen[(i * 3) + 1].ReadPin(pins.Data[bit]).TryGetValue(out bool high, out JtagError? readError))
                    return readError;
                if (high)
                    words[i] |= 1u << bit;
            }
        }

        return words;
    }

    /// <inheritdoc />
    public async ValueTask<Result<Unit, JtagError>> WriteAsync(IReadOnlyList<ParallelWord> words, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(words);
        using var stage = Log.Stage("bus.parallel.write");

        // Output enable stays high throughout, so the chip never drives against the data pins.
        var steps = words.SelectMany(w => new[]
        {
            (false, false, false, w.Address, (uint?)w.Data), (true, false, false, w.Address, w.Data),
            (true, false, true, w.Address, w.Data), (true, false, false, w.Address, w.Data), (false, false, false, w.Address, w.Data),
        }).Append((false, false, false, 0u, null)); // Finish with the data pins released.
        return (await RunAsync(steps, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? error) ? error : Unit.Value;
    }
}
