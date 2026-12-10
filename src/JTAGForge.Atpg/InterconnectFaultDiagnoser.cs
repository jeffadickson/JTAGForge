using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Atpg;

/// <summary>
/// Executes compiled interconnect ATPG plans and performs pin-exact diagnosis of stuck-at-0, stuck-at-1,
/// multi-fanout open pins, and wired-AND/wired-OR net-to-net bridge shorts.
/// <satisfies id="JF-ATPG-001"/>
/// </summary>
public static class InterconnectFaultDiagnoser
{
    /// <summary>Executes <paramref name="plan"/> in a single EXTEST batch and diagnoses any failing nets or pins.</summary>
    public static async ValueTask<Result<InterconnectTestReport, JtagError>> RunAsync(
        JtagChainSession session,
        IReadOnlyList<ChainTap> chain,
        InterconnectTestPlan plan,
        IReadOnlyDictionary<int, PinSafetyPolicy> policies,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(policies);

        using var stage = Log.Stage("atpg.interconnect.run");

        var framesPerStep = plan.Vectors.Select(v => v.TapFrames).ToList();
        Result<IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>, JtagError> shifted =
            await session.ShiftChainExtestBatchAsync(chain, framesPerStep, policies, cancellationToken).ConfigureAwait(false);
        if (!shifted.TryGetValue(out IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>>? captures, out JtagError? shiftErr))
            return shiftErr;

        // Always return pins to safe bypass after ATPG completes.
        if ((await session.ReleaseToSafeBypassAsync(cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? relErr))
            return relErr;

        IReadOnlyList<DiagnosedInterconnectFault> faults = Diagnose(plan, captures);
        return new InterconnectTestReport(
            plan.Algorithm,
            plan.Vectors.Count,
            plan.Nets.Count,
            plan.SkippedNets,
            faults.Count == 0,
            faults,
            BatchCount: 1);
    }

    /// <summary>Diagnoses interconnect faults from captured boundary-scan snapshots.</summary>
    public static IReadOnlyList<DiagnosedInterconnectFault> Diagnose(
        InterconnectTestPlan plan,
        IReadOnlyList<IReadOnlyDictionary<int, BsrSnapshot>> captures)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(captures);

        int netCount = plan.Nets.Count;
        int vecCount = plan.Vectors.Count;
        if (captures.Count != vecCount)
        {
            return
            [
                new DiagnosedInterconnectFault(
                    InterconnectFaultKind.Mismatch,
                    "<chain>",
                    null,
                    "<chain>",
                    "<chain>",
                    vecCount.ToString(),
                    captures.Count.ToString(),
                    $"Capture count ({captures.Count}) did not match vector count ({vecCount})."),
            ];
        }

        string[] expected = new string[netCount];
        string[][] observed = new string[netCount][];
        for (int n = 0; n < netCount; n++)
        {
            char[] expChars = new char[vecCount];
            for (int v = 0; v < vecCount; v++)
                expChars[v] = plan.Vectors[v].NetValues[n] ? '1' : '0';
            expected[n] = new string(expChars);

            TestableNet net = plan.Nets[n];
            observed[n] = new string[net.Receivers.Count];
            for (int r = 0; r < net.Receivers.Count; r++)
            {
                ChainPinEndpoint rx = net.Receivers[r];
                char[] obsChars = new char[vecCount];
                for (int v = 0; v < vecCount; v++)
                {
                    bool level = captures[v].TryGetValue(rx.TapIndex, out BsrSnapshot? snap)
                        && snap.ReadPin(rx.PortName).TryGetValue(out bool bit, out _)
                        && bit;
                    obsChars[v] = level ? '1' : '0';
                }

                observed[n][r] = new string(obsChars);
            }
        }

        var faults = new List<DiagnosedInterconnectFault>();
        var netFullyHandled = new bool[netCount];
        var receiverHandled = new bool[netCount][];
        for (int n = 0; n < netCount; n++)
            receiverHandled[n] = new bool[plan.Nets[n].Receivers.Count];

        // Pass 1: multi-fanout pin-exact opens (at least one receiver on the net passed while another failed).
        for (int n = 0; n < netCount; n++)
        {
            TestableNet net = plan.Nets[n];
            if (net.Receivers.Count < 2)
                continue;

            bool anyPassed = observed[n].Any(obs => obs == expected[n]);
            if (!anyPassed)
                continue;

            for (int r = 0; r < net.Receivers.Count; r++)
            {
                if (observed[n][r] == expected[n])
                {
                    receiverHandled[n][r] = true;
                    continue;
                }

                ChainPinEndpoint rx = net.Receivers[r];
                faults.Add(new DiagnosedInterconnectFault(
                    InterconnectFaultKind.OpenPin,
                    net.NetName,
                    null,
                    rx.RefDes,
                    rx.PortName,
                    expected[n],
                    observed[n][r],
                    $"Pin {rx.RefDes}.{rx.PortName} on net '{net.NetName}' failed while another receiver on the same net passed (pin-exact open)."));
                receiverHandled[n][r] = true;
            }

            netFullyHandled[n] = true;
        }

        // Pass 2: wired-AND / wired-OR 2-net bridge shorts.
        var bridgedNets = new HashSet<int>();
        for (int i = 0; i < netCount; i++)
        {
            if (netFullyHandled[i] || bridgedNets.Contains(i))
                continue;
            if (observed[i].All(o => o == expected[i]))
                continue;

            string obsI = observed[i][0];
            for (int j = i + 1; j < netCount; j++)
            {
                if (netFullyHandled[j] || bridgedNets.Contains(j))
                    continue;
                if (observed[j].All(o => o == expected[j]))
                    continue;

                string obsJ = observed[j][0];
                if (obsI != obsJ)
                    continue;

                string wiredAnd = BitwiseAnd(expected[i], expected[j]);
                string wiredOr = BitwiseOr(expected[i], expected[j]);
                bool isAnd = obsI == wiredAnd && wiredAnd != expected[i] && wiredAnd != expected[j];
                bool isOr = obsI == wiredOr && wiredOr != expected[i] && wiredOr != expected[j];
                if (!isAnd && !isOr)
                    continue;

                string mode = isAnd ? "wired-AND" : "wired-OR";
                ChainPinEndpoint rxI = plan.Nets[i].Receivers[0];
                faults.Add(new DiagnosedInterconnectFault(
                    InterconnectFaultKind.BridgeShort,
                    plan.Nets[i].NetName,
                    plan.Nets[j].NetName,
                    rxI.RefDes,
                    rxI.PortName,
                    expected[i],
                    obsI,
                    $"Bridge short ({mode}) between '{plan.Nets[i].NetName}' and '{plan.Nets[j].NetName}'."));
                bridgedNets.Add(i);
                bridgedNets.Add(j);
                netFullyHandled[i] = true;
                netFullyHandled[j] = true;
                break;
            }
        }

        // Pass 3: stuck-at-0, stuck-at-1, or residual mismatches.
        for (int n = 0; n < netCount; n++)
        {
            if (netFullyHandled[n])
                continue;

            TestableNet net = plan.Nets[n];
            for (int r = 0; r < net.Receivers.Count; r++)
            {
                if (receiverHandled[n][r] || observed[n][r] == expected[n])
                    continue;

                ChainPinEndpoint rx = net.Receivers[r];
                string obs = observed[n][r];
                bool allZero = obs.All(c => c == '0');
                bool allOne = obs.All(c => c == '1');

                if (allZero)
                {
                    faults.Add(new DiagnosedInterconnectFault(
                        InterconnectFaultKind.StuckAt0,
                        net.NetName,
                        null,
                        rx.RefDes,
                        rx.PortName,
                        expected[n],
                        obs,
                        $"Net '{net.NetName}' at {rx.RefDes}.{rx.PortName} read constant 0 (stuck-at-0 or unpulled open)."));
                }
                else if (allOne)
                {
                    faults.Add(new DiagnosedInterconnectFault(
                        InterconnectFaultKind.StuckAt1,
                        net.NetName,
                        null,
                        rx.RefDes,
                        rx.PortName,
                        expected[n],
                        obs,
                        $"Net '{net.NetName}' at {rx.RefDes}.{rx.PortName} read constant 1 (stuck-at-1 or pulled-up open)."));
                }
                else
                {
                    faults.Add(new DiagnosedInterconnectFault(
                        InterconnectFaultKind.Mismatch,
                        net.NetName,
                        null,
                        rx.RefDes,
                        rx.PortName,
                        expected[n],
                        obs,
                        $"Net '{net.NetName}' at {rx.RefDes}.{rx.PortName} observed '{obs}' instead of expected '{expected[n]}'."));
                }
            }
        }

        return faults;
    }

    private static string BitwiseAnd(string a, string b)
    {
        char[] c = new char[a.Length];
        for (int i = 0; i < a.Length; i++)
            c[i] = (a[i] == '1' && b[i] == '1') ? '1' : '0';
        return new string(c);
    }

    private static string BitwiseOr(string a, string b)
    {
        char[] c = new char[a.Length];
        for (int i = 0; i < a.Length; i++)
            c[i] = (a[i] == '1' || b[i] == '1') ? '1' : '0';
        return new string(c);
    }
}
