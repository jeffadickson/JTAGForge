using JTAGForge.Bsdl;
using JTAGForge.Tap;
using RailwayForge;

namespace JTAGForge.Buses;

internal enum PinLevel
{
    HiZ,
    Low,
    High,
}

/// <summary>Builds complete boundary-register frames for a bus and runs them in as few transport batches as possible.</summary>
internal sealed class BusFrames
{
    private const int MaxFramesPerBatch = 4000;

    private readonly BsdlCellGraph graph;
    private readonly PinSafetyPolicy policy;
    private readonly JtagChainSession session;
    private readonly IReadOnlyList<ChainTap> chain;
    private readonly int tapIndex;
    private readonly (string Pin, PinLevel Level)[] holds;

    private BusFrames(BsdlCellGraph graph, PinSafetyPolicy policy, JtagChainSession session, IReadOnlyList<ChainTap> chain, int tapIndex, (string, PinLevel)[] holds)
    {
        this.holds = holds;
        this.graph = graph;
        this.policy = policy;
        this.session = session;
        this.chain = chain;
        this.tapIndex = tapIndex;
    }

    /// <summary>Creates a frame builder. <paramref name="holds"/> are pins driven to a constant level in every frame (for example WP#).</summary>
    public static Result<BusFrames, JtagError> Create(
        JtagChainSession session, IReadOnlyList<ChainTap> chain, int tapIndex, PinSafetyPolicy policy,
        IReadOnlyDictionary<string, bool>? holds = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(policy);
        if (tapIndex < 0 || tapIndex >= chain.Count)
            return new JtagError.Validation("tapIndex", $"Tap index {tapIndex} is outside 0..{chain.Count - 1}.");
        if (chain[tapIndex].Model is not { } model)
            return new JtagError.Validation("chain", $"Device '{chain[tapIndex].Name}' has no BSDL model.");
        var frames = new BusFrames(new BsdlCellGraph(model), policy, session, chain, tapIndex,
            [.. (holds ?? new Dictionary<string, bool>()).Select(h => (h.Key, Level(h.Value)))]);

        // Building one frame proves every held pin exists, can be driven and passes the fence before hardware is touched.
        return frames.Frame().TryGetError(out JtagError? holdError) ? holdError : frames;
    }

    public BsdlCellGraph Graph => graph;

    /// <summary>Validates that every pin exists (as a port or package pin) before any hardware is touched.</summary>
    public Result<Unit, JtagError> RequirePins(params string[] pins)
    {
        foreach (string pin in pins)
        {
            if (!graph.TryGetPin(pin, out _))
                return new JtagError.Validation("pin", $"Pin '{pin}' is not a boundary-scan pin of {graph.Model.Entity}.");
        }

        return Unit.Value;
    }

    /// <summary>A frame with the listed pins driven or released; every other pin stays at its safe (disabled) state.</summary>
    public Result<byte[], JtagError> Frame(params (string Pin, PinLevel Level)[] pins)
    {
        byte[] frame = graph.BuildSafeBsrFrame();
        foreach ((string pin, PinLevel level) in holds.Concat(pins))
        {
            Result<Unit, JtagError> applied = level == PinLevel.HiZ
                ? graph.ApplyPinHiZ(frame, pin)
                : graph.ApplyPinDrive(frame, pin, level == PinLevel.High, policy);
            if (applied.TryGetError(out JtagError? error))
                return error;
        }

        return frame;
    }

    public static PinLevel Level(bool high) => high ? PinLevel.High : PinLevel.Low;

    /// <summary>Runs frames (chunked) through the session and returns one snapshot per frame: the pins after that frame was applied.</summary>
    public async ValueTask<Result<IReadOnlyList<BsrSnapshot>, JtagError>> RunAsync(
        IReadOnlyList<byte[]> frames, CancellationToken cancellationToken)
    {
        if (frames.Count == 0)
            return new JtagError.Validation("frames", "A bus operation produced no frames.");

        var all = new List<BsrSnapshot>(frames.Count);
        for (int offset = 0; offset < frames.Count; offset += MaxFramesPerBatch)
        {
            int count = Math.Min(MaxFramesPerBatch, frames.Count - offset);
            Result<IReadOnlyList<BsrSnapshot>, JtagError> run = await session
                .ShiftExtestBatchAsync(chain, tapIndex, [.. frames.Skip(offset).Take(count)], policy, cancellationToken)
                .ConfigureAwait(false);
            if (!run.TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
                return error;
            all.AddRange(snapshots);
        }

        return all;
    }

    public static Result<bool, JtagError> Read(BsrSnapshot snapshot, string pin) => snapshot.ReadPin(pin);
}
