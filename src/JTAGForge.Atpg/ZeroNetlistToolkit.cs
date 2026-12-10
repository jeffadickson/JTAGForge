using JTAGForge.Bsdl;
using JTAGForge.Netlist;
using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Atpg;

/// <summary>A net discovered by zero-netlist walking-1/0 probing.</summary>
/// <param name="Name">Generated net name (e.g. <c>NET_001</c>).</param>
/// <param name="Pins">Connected boundary-scan pins in canonical sorted order.</param>
public sealed record class DiscoveredNet(string Name, IReadOnlyList<NetPinRef> Pins);

/// <summary>An observable pin that stayed constant during zero-netlist discovery.</summary>
/// <param name="RefDes">Component reference designator.</param>
/// <param name="Pin">Port name.</param>
/// <param name="Level">Observed constant logic level.</param>
public sealed record class ConstantPinObservation(string RefDes, string Pin, bool Level);

/// <summary>Result of zero-netlist net discovery (<c>discover-nets</c>).</summary>
/// <param name="Nets">Multi-pin nets discovered across the scan chain.</param>
/// <param name="ConstantPins">Observable pins that never toggled under any safe driver.</param>
/// <param name="SkippedForbiddenPins">Pins skipped because they were forbidden by the safety policy or lacked output-enable control.</param>
/// <param name="ProbedDriverCount">Number of safe candidate drivers probed.</param>
/// <param name="Netlist">Generated <see cref="BoardNetlist"/> containing the discovered nets.</param>
public sealed record class DiscoveredNetlistReport(
    IReadOnlyList<DiscoveredNet> Nets,
    IReadOnlyList<ConstantPinObservation> ConstantPins,
    IReadOnlyList<string> SkippedForbiddenPins,
    int ProbedDriverCount,
    BoardNetlist Netlist);

/// <summary>Result of buzzing one pin (<c>buzz</c>).</summary>
/// <param name="RefDes">Reference designator of the buzzed device.</param>
/// <param name="Pin">Buzzed port name.</param>
/// <param name="Cycles">Number of high/low toggle cycles applied.</param>
/// <param name="SelfReadback">Observed readback on the buzzed pin itself (empty if output-only).</param>
/// <param name="CorrelatedPins">Other observable pins across the chain that toggled in phase with the buzzed pin.</param>
public sealed record class PinBuzzReport(
    string RefDes,
    string Pin,
    int Cycles,
    IReadOnlyList<bool> SelfReadback,
    IReadOnlyList<NetPinRef> CorrelatedPins);

/// <summary>Baseline sampled level of one pin for golden board signatures.</summary>
/// <param name="RefDes">Device reference designator.</param>
/// <param name="Pin">Port name.</param>
/// <param name="Level">Sampled logic level.</param>
public sealed record class GoldenPinBaseline(string RefDes, string Pin, bool Level);

/// <summary>Serializable known-good board signature (<c>golden-capture</c>).</summary>
/// <param name="BoardName">Logical board or probe identifier.</param>
/// <param name="ChainSummary">Chain device summary (name, entity, IDCODE).</param>
/// <param name="BaselinePins">Read-only SAMPLE levels for every observable pin.</param>
/// <param name="DiscoveredNets">Optional active connectivity nets when captured with <c>includeConnectivity</c>.</param>
public sealed record class GoldenBoardSignature(
    string BoardName,
    IReadOnlyList<string> ChainSummary,
    IReadOnlyList<GoldenPinBaseline> BaselinePins,
    IReadOnlyList<DiscoveredNet> DiscoveredNets);

/// <summary>One difference between a golden board signature and a candidate board signature.</summary>
/// <param name="Kind">Difference category (<c>Chain</c>, <c>BaselinePin</c>, <c>MissingNet</c>, <c>ExtraNet</c>).</param>
/// <param name="Target">Affected device, pin, or net.</param>
/// <param name="GoldenValue">Expected value from the golden signature.</param>
/// <param name="CandidateValue">Observed value from the candidate signature.</param>
public sealed record class GoldenDiffEntry(
    string Kind,
    string Target,
    string GoldenValue,
    string CandidateValue);

/// <summary>Result of comparing a candidate board signature against a golden board signature (<c>golden-diff</c>).</summary>
/// <param name="Matches">True when zero differences were found.</param>
/// <param name="Differences">All detected differences.</param>
public sealed record class GoldenDiffReport(bool Matches, IReadOnlyList<GoldenDiffEntry> Differences);

/// <summary>
/// Zero-netlist boundary-scan reverse-engineering toolkit: safe walking-1/0 net discovery,
/// interactive pin buzz continuity probing, and golden board signature capture and diff.
/// <satisfies id="JF-ATPG-002"/>
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public static class ZeroNetlistToolkit
{
    private sealed record CandidatePin(int TapIndex, string RefDes, PinCellBinding Binding, BsdlCellGraph Graph, PinSafetyPolicy Policy);

    /// <summary>
    /// Safely probes every tri-stateable, fence-approved pin one at a time (driving high then low while all other
    /// pins stay Hi-Z) to discover connected nets without a netlist.
    /// </summary>
    public static async ValueTask<Result<DiscoveredNetlistReport, JtagError>> DiscoverNetsAsync(
        JtagChainSession session,
        IReadOnlyList<ChainTap> chain,
        IReadOnlyDictionary<int, PinSafetyPolicy> policies,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(policies);

        using var stage = Log.Stage("atpg.discover_nets");

        var graphsByTap = new Dictionary<int, (BsdlCellGraph Graph, PinSafetyPolicy Policy)>();
        var drivers = new List<CandidatePin>();
        var observers = new List<CandidatePin>();
        var skipped = new List<string>();

        for (int i = 0; i < chain.Count; i++)
        {
            if (chain[i].Model is not { } model)
                continue;
            var graph = new BsdlCellGraph(model);
            PinSafetyPolicy policy = policies.TryGetValue(i, out PinSafetyPolicy? p) ? p : PinSafetyPolicy.Empty;
            graphsByTap[i] = (graph, policy);

            foreach (PinCellBinding pin in graph.Pins.OrderBy(p => p.PortName, StringComparer.OrdinalIgnoreCase))
            {
                var candidate = new CandidatePin(i, chain[i].Name, pin, graph, policy);
                if (pin.InputCell is not null)
                    observers.Add(candidate);

                if (pin.OutputCell is null)
                    continue;

                bool allowed = policy.CheckCanDrive(pin.PortName).IsOk
                    && (pin.PackagePin is null || policy.CheckCanDrive(pin.PackagePin).IsOk);
                if (!allowed || pin.ControlCell is null || pin.DisableValue is null)
                {
                    skipped.Add($"{chain[i].Name}.{pin.PortName}");
                    continue;
                }

                drivers.Add(candidate);
            }
        }

        if (drivers.Count == 0)
            return new JtagError.Validation("chain", "No safe, tri-stateable driveable pins were found in the chain.");

        // Frame 0: all safe Hi-Z baseline. Then for each driver: High, Low.
        var steps = new List<IReadOnlyDictionary<int, byte[]>>(1 + drivers.Count * 2);
        steps.Add(BuildSafeStep(graphsByTap));

        foreach (CandidatePin drv in drivers)
        {
            Dictionary<int, byte[]> highStep = BuildSafeStep(graphsByTap);
            if (drv.Graph.ApplyPinDrive(highStep[drv.TapIndex], drv.Binding.PortName, true, drv.Policy).TryGetError(out JtagError? errHi))
                return errHi;
            steps.Add(highStep);

            Dictionary<int, byte[]> lowStep = BuildSafeStep(graphsByTap);
            if (drv.Graph.ApplyPinDrive(lowStep[drv.TapIndex], drv.Binding.PortName, false, drv.Policy).TryGetError(out JtagError? errLo))
                return errLo;
            steps.Add(lowStep);
        }

        Result<IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>, JtagError> shifted =
            await session.ShiftChainExtestBatchAsync(chain, steps, policies, cancellationToken).ConfigureAwait(false);
        if (!shifted.TryGetValue(out IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>? captures, out JtagError? shiftErr))
            return shiftErr;

        if ((await session.ReleaseToSafeBypassAsync(cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? relErr))
            return relErr;

        // Union-Find over all pins that appear as drivers or observers.
        var allPinKeys = new Dictionary<string, NetPinRef>(StringComparer.OrdinalIgnoreCase);
        foreach (CandidatePin p in drivers.Concat(observers))
        {
            string key = PinKey(p.RefDes, p.Binding.PortName);
            allPinKeys.TryAdd(key, new NetPinRef(p.RefDes, p.Binding.PortName));
        }

        var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in allPinKeys.Keys)
            parent[key] = key;

        string Find(string x)
        {
            while (!parent[x].Equals(x, StringComparison.OrdinalIgnoreCase))
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        void Union(string a, string b)
        {
            string ra = Find(a);
            string rb = Find(b);
            if (!ra.Equals(rb, StringComparison.OrdinalIgnoreCase))
                parent[rb] = ra;
        }

        var toggledObservers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int d = 0; d < drivers.Count; d++)
        {
            CandidatePin drv = drivers[d];
            string drvKey = PinKey(drv.RefDes, drv.Binding.PortName);
            IReadOnlyDictionary<int, BsrSnapshot> hiSnap = captures[1 + d * 2];
            IReadOnlyDictionary<int, BsrSnapshot> loSnap = captures[2 + d * 2];

            foreach (CandidatePin obs in observers)
            {
                string obsKey = PinKey(obs.RefDes, obs.Binding.PortName);
                bool hi = ReadBit(hiSnap, obs.TapIndex, obs.Binding.PortName);
                bool lo = ReadBit(loSnap, obs.TapIndex, obs.Binding.PortName);
                if (hi && !lo)
                {
                    toggledObservers.Add(obsKey);
                    if (!obsKey.Equals(drvKey, StringComparison.OrdinalIgnoreCase))
                        Union(drvKey, obsKey);
                }
            }
        }

        var groups = new Dictionary<string, List<NetPinRef>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, NetPinRef pinRef) in allPinKeys)
        {
            string root = Find(key);
            if (!groups.TryGetValue(root, out List<NetPinRef>? list))
                groups[root] = list = [];
            list.Add(pinRef);
        }

        List<List<NetPinRef>> multiPinGroups = groups.Values
            .Where(g => g.Count >= 2)
            .Select(g => g.OrderBy(p => p.RefDes, StringComparer.OrdinalIgnoreCase)
                          .ThenBy(p => p.Pin, StringComparer.OrdinalIgnoreCase)
                          .ToList())
            .OrderBy(g => g[0].RefDes, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g[0].Pin, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var discoveredNets = new List<DiscoveredNet>(multiPinGroups.Count);
        var boardNets = new List<BoardNet>(multiPinGroups.Count);
        for (int i = 0; i < multiPinGroups.Count; i++)
        {
            string netName = $"NET_{i + 1:D3}";
            discoveredNets.Add(new DiscoveredNet(netName, multiPinGroups[i]));
            boardNets.Add(new BoardNet(netName, NetKind.Signal, multiPinGroups[i]));
        }

        var constantPins = new List<ConstantPinObservation>();
        foreach (CandidatePin obs in observers)
        {
            string key = PinKey(obs.RefDes, obs.Binding.PortName);
            if (!toggledObservers.Contains(key))
            {
                bool baseLevel = ReadBit(captures[0], obs.TapIndex, obs.Binding.PortName);
                constantPins.Add(new ConstantPinObservation(obs.RefDes, obs.Binding.PortName, baseLevel));
            }
        }

        var components = chain
            .Where(c => c.Model is not null)
            .Select(c => new BoardComponent(c.Name, c.Model!.Entity))
            .ToList();
        var netlist = new BoardNetlist("discovered", components, boardNets);

        return new DiscoveredNetlistReport(discoveredNets, constantPins, skipped, drivers.Count, netlist);
    }

    /// <summary>
    /// Safely toggles one pin <paramref name="cycles"/> times (high/low) and reports all pins across the chain
    /// that toggled in sync with it.
    /// </summary>
    public static async ValueTask<Result<PinBuzzReport, JtagError>> BuzzPinAsync(
        JtagChainSession session,
        IReadOnlyList<ChainTap> chain,
        int tapIndex,
        string pinOrPort,
        int cycles,
        IReadOnlyDictionary<int, PinSafetyPolicy> policies,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(policies);

        using var stage = Log.Stage("atpg.buzz");
        if (cycles is < 1 or > 64)
            return new JtagError.Validation("cycles", "Buzz cycles must be in 1..64.");
        if (tapIndex < 0 || tapIndex >= chain.Count || chain[tapIndex].Model is null)
            return new JtagError.Validation("tap", $"Tap index {tapIndex} does not refer to a BSDL device.");

        var graphsByTap = new Dictionary<int, (BsdlCellGraph Graph, PinSafetyPolicy Policy)>();
        for (int i = 0; i < chain.Count; i++)
        {
            if (chain[i].Model is not { } model)
                continue;
            PinSafetyPolicy p = policies.TryGetValue(i, out PinSafetyPolicy? found) ? found : PinSafetyPolicy.Empty;
            graphsByTap[i] = (new BsdlCellGraph(model), p);
        }

        (BsdlCellGraph targetGraph, PinSafetyPolicy targetPolicy) = graphsByTap[tapIndex];
        if (!targetGraph.TryGetPin(pinOrPort, out PinCellBinding? targetPin))
            return new JtagError.Validation("pin", $"Unknown pin or port '{pinOrPort}' on {chain[tapIndex].Name}.");

        var steps = new List<IReadOnlyDictionary<int, byte[]>>(cycles * 2);
        for (int c = 0; c < cycles; c++)
        {
            Dictionary<int, byte[]> hiStep = BuildSafeStep(graphsByTap);
            if (targetGraph.ApplyPinDrive(hiStep[tapIndex], targetPin.PortName, true, targetPolicy).TryGetError(out JtagError? errHi))
                return errHi;
            steps.Add(hiStep);

            Dictionary<int, byte[]> loStep = BuildSafeStep(graphsByTap);
            if (targetGraph.ApplyPinDrive(loStep[tapIndex], targetPin.PortName, false, targetPolicy).TryGetError(out JtagError? errLo))
                return errLo;
            steps.Add(loStep);
        }

        Result<IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>, JtagError> shifted =
            await session.ShiftChainExtestBatchAsync(chain, steps, policies, cancellationToken).ConfigureAwait(false);
        if (!shifted.TryGetValue(out IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>? captures, out JtagError? shiftErr))
            return shiftErr;

        if ((await session.ReleaseToSafeBypassAsync(cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? relErr))
            return relErr;

        var selfReadback = new List<bool>(steps.Count);
        if (targetPin.InputCell is not null)
        {
            for (int s = 0; s < captures.Count; s++)
                selfReadback.Add(ReadBit(captures[s], tapIndex, targetPin.PortName));
        }

        var correlated = new List<NetPinRef>();
        for (int i = 0; i < chain.Count; i++)
        {
            if (!graphsByTap.TryGetValue(i, out var entry))
                continue;
            foreach (PinCellBinding pin in entry.Graph.Pins.OrderBy(p => p.PortName, StringComparer.OrdinalIgnoreCase))
            {
                if (pin.InputCell is null)
                    continue;
                if (i == tapIndex && pin.PortName.Equals(targetPin.PortName, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool matches = true;
                for (int s = 0; s < captures.Count; s++)
                {
                    bool expected = (s % 2) == 0;
                    if (ReadBit(captures[s], i, pin.PortName) != expected)
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                    correlated.Add(new NetPinRef(chain[i].Name, pin.PortName));
            }
        }

        return new PinBuzzReport(chain[tapIndex].Name, targetPin.PortName, cycles, selfReadback, correlated);
    }

    /// <summary>
    /// Captures a known-good board signature: always performs read-only <c>SAMPLE</c> across the chain,
    /// and optionally runs active connectivity discovery when <paramref name="includeConnectivity"/> is true.
    /// </summary>
    public static async ValueTask<Result<GoldenBoardSignature, JtagError>> CaptureGoldenSignatureAsync(
        JtagChainSession session,
        IReadOnlyList<ChainTap> chain,
        IReadOnlyDictionary<int, PinSafetyPolicy> policies,
        string boardName,
        bool includeConnectivity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(policies);

        using var stage = Log.Stage("atpg.golden_capture");

        Result<IReadOnlyDictionary<int, BsrSnapshot>, JtagError> sampled =
            await session.SampleChainAsync(chain, cancellationToken).ConfigureAwait(false);
        if (!sampled.TryGetValue(out IReadOnlyDictionary<int, BsrSnapshot>? snaps, out JtagError? sampleErr))
            return sampleErr;

        var chainSummary = chain
            .Select(c => $"{c.Name}:{(c.Model?.Entity ?? "BYPASS")}:0x{c.IdCode:X8}")
            .ToList();

        var baseline = new List<GoldenPinBaseline>();
        for (int i = 0; i < chain.Count; i++)
        {
            if (!snaps.TryGetValue(i, out BsrSnapshot? snap))
                continue;
            foreach (KeyValuePair<string, bool> kv in snap.ReadAllPins().OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                baseline.Add(new GoldenPinBaseline(chain[i].Name, kv.Key, kv.Value));
        }

        IReadOnlyList<DiscoveredNet> nets = [];
        if (includeConnectivity)
        {
            Result<DiscoveredNetlistReport, JtagError> disc =
                await DiscoverNetsAsync(session, chain, policies, cancellationToken).ConfigureAwait(false);
            if (!disc.TryGetValue(out DiscoveredNetlistReport? report, out JtagError? discErr))
                return discErr;
            nets = report.Nets;
        }

        return new GoldenBoardSignature(boardName, chainSummary, baseline, nets);
    }

    /// <summary>Compares a candidate board signature against a golden signature.</summary>
    public static GoldenDiffReport DiffGoldenSignatures(GoldenBoardSignature golden, GoldenBoardSignature candidate)
    {
        ArgumentNullException.ThrowIfNull(golden);
        ArgumentNullException.ThrowIfNull(candidate);

        var diffs = new List<GoldenDiffEntry>();

        if (!golden.ChainSummary.SequenceEqual(candidate.ChainSummary, StringComparer.OrdinalIgnoreCase))
        {
            diffs.Add(new GoldenDiffEntry(
                "Chain",
                "chain",
                string.Join(", ", golden.ChainSummary),
                string.Join(", ", candidate.ChainSummary)));
        }

        var candPins = candidate.BaselinePins.ToDictionary(
            p => PinKey(p.RefDes, p.Pin), p => p.Level, StringComparer.OrdinalIgnoreCase);
        foreach (GoldenPinBaseline gp in golden.BaselinePins)
        {
            string key = PinKey(gp.RefDes, gp.Pin);
            if (!candPins.TryGetValue(key, out bool candLevel))
                diffs.Add(new GoldenDiffEntry("BaselinePin", key, gp.Level ? "1" : "0", "<missing>"));
            else if (candLevel != gp.Level)
                diffs.Add(new GoldenDiffEntry("BaselinePin", key, gp.Level ? "1" : "0", candLevel ? "1" : "0"));
        }

        static string CanonicalNet(DiscoveredNet n) =>
            string.Join("+", n.Pins
                .Select(p => PinKey(p.RefDes, p.Pin))
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));

        var goldenNets = golden.DiscoveredNets.Select(CanonicalNet).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candNets = candidate.DiscoveredNets.Select(CanonicalNet).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string missing in goldenNets.Except(candNets, StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            diffs.Add(new GoldenDiffEntry("MissingNet", missing, missing, "<absent>"));

        foreach (string extra in candNets.Except(goldenNets, StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            diffs.Add(new GoldenDiffEntry("ExtraNet", extra, "<absent>", extra));

        return new GoldenDiffReport(diffs.Count == 0, diffs);
    }

    private static Dictionary<int, byte[]> BuildSafeStep(Dictionary<int, (BsdlCellGraph Graph, PinSafetyPolicy Policy)> graphsByTap)
    {
        var step = new Dictionary<int, byte[]>(graphsByTap.Count);
        foreach ((int tapIndex, (BsdlCellGraph graph, _)) in graphsByTap)
            step[tapIndex] = graph.BuildSafeBsrFrame();
        return step;
    }

    private static bool ReadBit(IReadOnlyDictionary<int, BsrSnapshot> step, int tapIndex, string portName) =>
        step.TryGetValue(tapIndex, out BsrSnapshot? snap)
        && snap.ReadPin(portName).TryGetValue(out bool level, out _)
        && level;

    private static string PinKey(string refDes, string pin) => $"{refDes}.{pin}";
}
