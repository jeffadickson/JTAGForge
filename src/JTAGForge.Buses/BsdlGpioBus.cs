using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>
/// Fence-checked boundary-scan GPIO bus for arbitrary pin control (resets, straps, muxes, custom protocols).
/// Every operation compiles into a single EXTEST batch and validates against <see cref="PinSafetyPolicy"/> first.
/// <satisfies id="JF-BUS-001"/>
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public sealed class BsdlGpioBus : IGpioBus
{
    private readonly BusFrames frames;
    private readonly Dictionary<string, PinLevel> activeDrives = new(StringComparer.OrdinalIgnoreCase);

    private BsdlGpioBus(BusFrames frames) => this.frames = frames;

    /// <summary>
    /// Creates a GPIO bus bound to <paramref name="tapIndex"/> on <paramref name="chain"/>. Pins in <paramref name="holds"/> keep
    /// their level until this bus writes or releases them.
    /// </summary>
    public static Result<BsdlGpioBus, JtagError> Create(
        JtagChainSession session,
        IReadOnlyList<ChainTap> chain,
        int tapIndex,
        PinSafetyPolicy policy,
        IReadOnlyDictionary<string, bool>? holds = null) =>
        BusFrames.Create(session, chain, tapIndex, policy, holds).Map(f => new BsdlGpioBus(f));

    /// <inheritdoc />
    public async ValueTask<Result<Unit, JtagError>> WritePinAsync(string pinOrPort, bool high, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.gpio.write");
        if (frames.RequirePins(pinOrPort).TryGetError(out JtagError? pinErr))
            return pinErr;

        var next = new Dictionary<string, PinLevel>(activeDrives, StringComparer.OrdinalIgnoreCase)
        {
            [pinOrPort] = BusFrames.Level(high),
        };
        if (!BuildFrame(next).TryGetValue(out byte[]? frame, out JtagError? err))
            return err;
        if ((await frames.RunAsync([frame], cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? runErr))
            return runErr;

        activeDrives[pinOrPort] = BusFrames.Level(high);
        return Unit.Value;
    }

    /// <inheritdoc />
    public async ValueTask<Result<Unit, JtagError>> ReleasePinAsync(string pinOrPort, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.gpio.release");
        if (frames.RequirePins(pinOrPort).TryGetError(out JtagError? pinErr))
            return pinErr;

        var next = new Dictionary<string, PinLevel>(activeDrives, StringComparer.OrdinalIgnoreCase)
        {
            [pinOrPort] = PinLevel.HiZ,
        };
        if (!BuildFrame(next).TryGetValue(out byte[]? frame, out JtagError? err))
            return err;
        if ((await frames.RunAsync([frame], cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? runErr))
            return runErr;

        activeDrives[pinOrPort] = PinLevel.HiZ; // Kept, so that a held pin stays released too.
        return Unit.Value;
    }

    /// <inheritdoc />
    public async ValueTask<Result<bool, JtagError>> ReadPinAsync(string pinOrPort, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.gpio.read");
        if (frames.RequirePins(pinOrPort).TryGetError(out JtagError? pinErr))
            return pinErr;

        if (!BuildFrame(activeDrives).TryGetValue(out byte[]? frame, out JtagError? err))
            return err;
        if (!(await frames.RunAsync([frame], cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snaps, out JtagError? runErr))
            return runErr;

        return snaps[0].ReadPin(pinOrPort);
    }

    /// <inheritdoc />
    public async ValueTask<Result<IReadOnlyList<bool>, JtagError>> PulsePinAsync(
        string pinOrPort, bool activeHigh, int cycles, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.gpio.pulse");
        if (cycles is < 1 or > 64)
            return new JtagError.Validation("cycles", "Pulse cycles must be in 1..64.");
        if (frames.RequirePins(pinOrPort).TryGetError(out JtagError? pinErr))
            return pinErr;

        var batch = new List<byte[]>(cycles * 2);
        for (int i = 0; i < cycles; i++)
        {
            var act = new Dictionary<string, PinLevel>(activeDrives, StringComparer.OrdinalIgnoreCase)
            {
                [pinOrPort] = BusFrames.Level(activeHigh),
            };
            if (!BuildFrame(act).TryGetValue(out byte[]? f1, out JtagError? e1))
                return e1;
            batch.Add(f1);

            var inact = new Dictionary<string, PinLevel>(activeDrives, StringComparer.OrdinalIgnoreCase)
            {
                [pinOrPort] = BusFrames.Level(!activeHigh),
            };
            if (!BuildFrame(inact).TryGetValue(out byte[]? f2, out JtagError? e2))
                return e2;
            batch.Add(f2);
        }

        if (!(await frames.RunAsync(batch, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snaps, out JtagError? runErr))
            return runErr;

        activeDrives[pinOrPort] = BusFrames.Level(!activeHigh);
        var readback = new List<bool>(snaps.Count);
        foreach (BsrSnapshot snap in snaps)
        {
            if (snap.ReadPin(pinOrPort).TryGetValue(out bool level, out _))
                readback.Add(level);
        }

        return readback;
    }

    private Result<byte[], JtagError> BuildFrame(Dictionary<string, PinLevel> drives) =>
        frames.Frame([.. drives.Select(kv => (kv.Key, kv.Value))]);
}
