using JTAGForge.Bsdl;
using JTAGForge.Netlist;
using JTAGForge.Tap;
using RailwayForge;

namespace JTAGForge.Atpg;

/// <summary>
/// Generates deterministic IEEE 1149.1 interconnect test vectors (Modified Counting, True/Complement,
/// Walking-1, Walking-0) and compiles board netlists + BSDL graphs into fence-checked test plans.
/// <satisfies id="JF-ATPG-001"/>
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public static class InterconnectVectorGenerator
{
    /// <summary>
    /// Generates a vector matrix <c>patterns[vectorIndex][netIndex]</c> for <paramref name="netCount"/> nets.
    /// </summary>
    public static Result<bool[][], JtagError> GeneratePatterns(int netCount, InterconnectAlgorithm algorithm)
    {
        if (netCount < 1)
            return new JtagError.Validation("netCount", "At least one testable net is required.");

        switch (algorithm)
        {
            case InterconnectAlgorithm.ModifiedCounting:
            {
                int k = ModifiedCountingWidth(netCount);
                return BuildModifiedCounting(netCount, k);
            }

            case InterconnectAlgorithm.TrueComplement:
            {
                int k = ModifiedCountingWidth(netCount);
                bool[][] trueHalf = BuildModifiedCounting(netCount, k);
                var both = new bool[k * 2][];
                for (int v = 0; v < k; v++)
                {
                    both[v] = trueHalf[v];
                    var comp = new bool[netCount];
                    for (int n = 0; n < netCount; n++)
                        comp[n] = !trueHalf[v][n];
                    both[k + v] = comp;
                }

                return both;
            }

            case InterconnectAlgorithm.WalkingOne:
            {
                var vectors = new bool[netCount][];
                for (int v = 0; v < netCount; v++)
                {
                    var row = new bool[netCount];
                    row[v] = true;
                    vectors[v] = row;
                }

                return vectors;
            }

            case InterconnectAlgorithm.WalkingZero:
            {
                var vectors = new bool[netCount][];
                for (int v = 0; v < netCount; v++)
                {
                    var row = new bool[netCount];
                    Array.Fill(row, true);
                    row[v] = false;
                    vectors[v] = row;
                }

                return vectors;
            }

            default:
                return new JtagError.Validation("algorithm", $"Unknown interconnect algorithm '{algorithm}'.");
        }
    }

    /// <summary>
    /// Compiles <paramref name="chain"/> and <paramref name="netlist"/> into a fence-checked
    /// <see cref="InterconnectTestPlan"/> with zero multi-driver bus contention.
    /// </summary>
    public static Result<InterconnectTestPlan, JtagError> BuildPlan(
        IReadOnlyList<ChainTap> chain,
        BoardNetlist netlist,
        IReadOnlyDictionary<int, PinSafetyPolicy> policies,
        InterconnectAlgorithm algorithm = InterconnectAlgorithm.TrueComplement)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(netlist);
        ArgumentNullException.ThrowIfNull(policies);

        var tapMap = new Dictionary<string, (int TapIndex, BsdlCellGraph Graph, PinSafetyPolicy Policy)>(StringComparer.OrdinalIgnoreCase);
        var graphsByTap = new Dictionary<int, (BsdlCellGraph Graph, PinSafetyPolicy Policy)>();
        for (int i = 0; i < chain.Count; i++)
        {
            if (chain[i].Model is not { } model)
                continue;
            var graph = new BsdlCellGraph(model);
            PinSafetyPolicy policy = policies.TryGetValue(i, out PinSafetyPolicy? p) ? p : PinSafetyPolicy.Empty;
            tapMap[chain[i].Name] = (i, graph, policy);
            graphsByTap[i] = (graph, policy);
        }

        if (graphsByTap.Count == 0)
            return new JtagError.Validation("chain", "Chain contains no BSDL-described devices.");

        var testableNets = new List<TestableNet>();
        var skippedNets = new List<SkippedNet>();

        foreach (BoardNet net in netlist.Nets.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (net.Kind != NetKind.Signal)
            {
                skippedNets.Add(new SkippedNet(net.Name, $"Non-signal net ({net.Kind})."));
                continue;
            }

            var endpoints = new List<ChainPinEndpoint>();
            var seenEndpoint = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (NetPinRef pinRef in net.Pins)
            {
                if (!tapMap.TryGetValue(pinRef.RefDes, out var tapInfo))
                    continue;
                if (!tapInfo.Graph.TryGetPin(pinRef.Pin, out PinCellBinding? binding))
                    continue;

                string key = $"{tapInfo.TapIndex}:{binding.PortName}";
                if (!seenEndpoint.Add(key))
                    continue;

                bool policyAllows = tapInfo.Policy.CheckCanDrive(net.Name).IsOk
                    && tapInfo.Policy.CheckCanDrive(binding.PortName).IsOk
                    && (binding.PackagePin is null || tapInfo.Policy.CheckCanDrive(binding.PackagePin).IsOk);

                bool canDrive = binding.OutputCell is not null && policyAllows;
                bool canObserve = binding.InputCell is not null;
                endpoints.Add(new ChainPinEndpoint(
                    tapInfo.TapIndex,
                    chain[tapInfo.TapIndex].Name,
                    binding.PortName,
                    binding.PackagePin,
                    canDrive,
                    canObserve));
            }

            if (endpoints.Count < 2)
            {
                skippedNets.Add(new SkippedNet(net.Name, "Fewer than two boundary-scan endpoints on this net."));
                continue;
            }

            ChainPinEndpoint? driver = endpoints.FirstOrDefault(e => e.CanDrive);
            if (driver is null)
            {
                skippedNets.Add(new SkippedNet(net.Name, "No fence-approved driveable boundary-scan pin on this net."));
                continue;
            }

            var receivers = endpoints
                .Where(e => !(e.TapIndex == driver.TapIndex && e.PortName.Equals(driver.PortName, StringComparison.OrdinalIgnoreCase)) && e.CanObserve)
                .ToList();
            if (receivers.Count == 0)
            {
                skippedNets.Add(new SkippedNet(net.Name, "No distinct observable receiver pin on this net."));
                continue;
            }

            testableNets.Add(new TestableNet(net.Name, driver, receivers));
        }

        if (testableNets.Count == 0)
            return new JtagError.Validation("netlist", "No testable JTAG-to-JTAG signal nets were found in the netlist.");

        if (!GeneratePatterns(testableNets.Count, algorithm).TryGetValue(out bool[][]? patterns, out JtagError? patErr))
            return patErr;

        var vectors = new List<InterconnectVector>(patterns.Length);
        for (int v = 0; v < patterns.Length; v++)
        {
            var tapFrames = new Dictionary<int, byte[]>(graphsByTap.Count);
            foreach ((int tapIndex, (BsdlCellGraph graph, _)) in graphsByTap)
                tapFrames[tapIndex] = graph.BuildSafeBsrFrame();

            for (int n = 0; n < testableNets.Count; n++)
            {
                ChainPinEndpoint drv = testableNets[n].Driver;
                (BsdlCellGraph graph, PinSafetyPolicy policy) = graphsByTap[drv.TapIndex];
                if (graph.ApplyPinDrive(tapFrames[drv.TapIndex], drv.PortName, patterns[v][n], policy).TryGetError(out JtagError? driveErr))
                    return driveErr;
            }

            foreach ((int tapIndex, (BsdlCellGraph graph, PinSafetyPolicy policy)) in graphsByTap)
            {
                if (graph.VerifyFrameSafety(tapFrames[tapIndex], policy).TryGetError(out JtagError? fenceErr))
                    return fenceErr;
            }

            vectors.Add(new InterconnectVector(v, patterns[v], tapFrames));
        }

        return new InterconnectTestPlan(algorithm, testableNets, skippedNets, vectors);
    }

    private static int ModifiedCountingWidth(int netCount)
    {
        int k = 1;
        while ((1 << k) < netCount + 2)
            k++;
        return k;
    }

    private static bool[][] BuildModifiedCounting(int netCount, int k)
    {
        var vectors = new bool[k][];
        for (int v = 0; v < k; v++)
        {
            var row = new bool[netCount];
            for (int n = 0; n < netCount; n++)
            {
                int code = n + 1; // 1..netCount, never 0 and never (2^k - 1)
                row[n] = ((code >> v) & 1) != 0;
            }

            vectors[v] = row;
        }

        return vectors;
    }
}
