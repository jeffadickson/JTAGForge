using JTAGForge.Bsdl;
using JTAGForge.Tap;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>TAP simulator, chain discovery and EXTEST session tests (simulated evidence only, not bench results).</summary>
public class TapAndChainTests
{
    private const uint BenchId = 0x0000081Bu;
    private const uint AcId = 0xA000101Fu;

    private sealed record Rig(
        BoundaryScanSimulatedTransport Transport,
        WireTraceRecorder Trace,
        JtagChainSession Session,
        IReadOnlyList<ChainTap> Chain,
        IReadOnlyList<BsdlModel> Catalog,
        SimulatedBsdlTap Bench,
        BsdlCellGraph BenchGraph);

    private static Rig SingleTap()
    {
        BsdlModel bench = Bench();
        var tap = new SimulatedBsdlTap("U1", 8, bench, BenchId);
        var transport = new BoundaryScanSimulatedTransport([tap]);
        transport.ConnectLoopback(tap, "LOOP_A", tap, "LOOP_B");
        var trace = new WireTraceRecorder(transport);
        return new Rig(transport, trace, new JtagChainSession(trace),
            [new ChainTap("U1", 8, bench, BenchId)], [bench], tap, new BsdlCellGraph(bench));
    }

    private static Rig ThreeTap()
    {
        BsdlModel bench = Bench();
        BsdlModel ac = Ac();
        var u1 = new SimulatedBsdlTap("U1", 8, bench, BenchId);
        var u2 = SimulatedBsdlTap.Bypass("U2", 4);
        var u3 = new SimulatedBsdlTap("U3", 5, ac, AcId);
        var transport = new BoundaryScanSimulatedTransport([u1, u2, u3]);
        var trace = new WireTraceRecorder(transport);
        return new Rig(transport, trace, new JtagChainSession(trace),
            [new ChainTap("U1", 8, bench, BenchId), new ChainTap("U2", 4, null), new ChainTap("U3", 5, ac, AcId)],
            [bench, ac], u1, new BsdlCellGraph(bench));
    }

    private static byte[] LoopFrame(BsdlCellGraph g, bool high)
    {
        byte[] frame = g.BuildSafeBsrFrame();
        Ok(g.ApplyPinDrive(frame, "LOOP_A", high, PinSafetyPolicy.Empty));
        return frame;
    }

    /// <verifies id="JF-TAP-001"/>
    [Fact]
    public async Task Single_device_chain_is_discovered_and_identified()
    {
        Rig r = SingleTap();

        var devices = Ok(await r.Session.DiscoverAsync(r.Catalog, CancellationToken.None));

        DiscoveredDevice d = Assert.Single(devices);
        Assert.Equal(BenchId, d.IdCode);
        Assert.False(d.IsBypass);
        Assert.Equal("GW2A_LV18PG256_BENCH", d.MatchedEntity);
        Assert.Equal(8, d.InstructionLength);
    }

    /// <verifies id="JF-TAP-001"/>
    [Fact]
    public async Task Three_device_chain_with_a_bypass_neighbor_is_discovered_in_tdo_order()
    {
        Rig r = ThreeTap();

        var devices = Ok(await r.Session.DiscoverAsync(r.Catalog, CancellationToken.None));

        Assert.Equal(3, devices.Count);
        Assert.Equal(BenchId, devices[0].IdCode);
        Assert.Equal("GW2A_LV18PG256_BENCH", devices[0].MatchedEntity);
        Assert.True(devices[1].IsBypass);
        Assert.Null(devices[1].IdCode);
        Assert.Null(devices[1].MatchedEntity);
        Assert.Equal(AcId, devices[2].IdCode);
        Assert.Equal("AC_TEST_DEVICE", devices[2].MatchedEntity);
        Assert.Equal(5, devices[2].InstructionLength);
    }

    /// <verifies id="JF-TAP-001"/>
    [Fact]
    public async Task Sample_unpacks_the_selected_device_past_bypass_neighbors()
    {
        Rig r = ThreeTap();
        r.Bench.SetExternalInput("MISO", true);
        r.Transport.Taps[2].SetExternalInput("SER_P", true);
        r.Transport.Taps[2].SetExternalInput("UP(1)", true);

        BsrSnapshot first = Ok(await r.Session.SampleAsync(r.Chain, 0, CancellationToken.None));
        BsrSnapshot last = Ok(await r.Session.SampleAsync(r.Chain, 2, CancellationToken.None));

        Assert.True(Ok(first.ReadPin("MISO")));
        Assert.False(Ok(first.ReadPin("SCK")));
        Assert.True(Ok(last.ReadPin("SER_P")));
        Assert.True(Ok(last.ReadPin("UP(1)")));
        Assert.False(Ok(last.ReadPin("SER_N")));
        Assert.False(Ok(last.ReadPin("UP(0)")));
        Assert.True(last.ReadAllPins()["SER_P"]);
        Assert.Contains("SAMPLE", r.Transport.Taps[2].ExecutedInstructions[^1]);
        Assert.Equal("BYPASS", r.Transport.Taps[1].ExecutedInstructions[^1]);
    }

    /// <verifies id="JF-SAFE-001"/>
    [Fact]
    public async Task Arming_preloads_the_safe_frame_before_extest_and_leaves_outputs_disabled()
    {
        Rig r = SingleTap();

        Ok(await r.Session.EnterExtestSafeAsync(r.Chain, 0, CancellationToken.None));

        Assert.Equal(["PRELOAD", "EXTEST"], r.Bench.ExecutedInstructions);
        Assert.NotNull(r.Bench.LatchAtExtestEntry);
        Assert.Equal(r.BenchGraph.BuildSafeBsrFrame(), r.Bench.LatchAtExtestEntry);
        Assert.True(r.Bench.IsExtest);
        Assert.Null(r.Bench.DrivenLevel("CS_N"));
        Assert.Null(r.Bench.DrivenLevel("LOOP_A"));
        Assert.Equal(0, r.Session.ArmedTap);
        Assert.Equal(1, r.Trace.BatchCount);
    }

    /// <verifies id="JF-TAP-002"/>
    [Fact]
    public async Task Eight_extest_frames_use_one_transport_batch_and_each_response_is_observed_over_loopback()
    {
        Rig r = SingleTap();
        PinSafetyPolicy fence = new(["PWR_EN"]);
        Ok(await r.Session.EnterExtestSafeAsync(r.Chain, 0, CancellationToken.None));
        int before = r.Trace.BatchCount;
        const int pattern = 0xA5;
        List<byte[]> frames = [.. Enumerable.Range(0, 8).Select(i => LoopFrame(r.BenchGraph, ((pattern >> i) & 1) != 0))];

        var snapshots = Ok(await r.Session.ShiftExtestBatchAsync(r.Chain, 0, frames, fence, CancellationToken.None));

        Assert.Equal(before + 1, r.Trace.BatchCount);
        Assert.True(r.Trace.Entries[^1].Succeeded);
        Assert.Equal(8, snapshots.Count);
        for (int i = 0; i < 8; i++)
            Assert.Equal(((pattern >> i) & 1) != 0, Ok(snapshots[i].ReadPin("LOOP_B")));
    }

    /// <verifies id="JF-TAP-002"/>
    [Fact]
    public async Task Unarmed_batch_arms_first_and_total_round_trips_stay_minimal()
    {
        Rig r = SingleTap();

        Ok(await r.Session.ShiftExtestBatchAsync(r.Chain, 0, [LoopFrame(r.BenchGraph, true)], PinSafetyPolicy.Empty, CancellationToken.None));

        Assert.Equal(2, r.Trace.BatchCount);
        Assert.Equal(0, r.Session.ArmedTap);
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public async Task Frame_that_enables_a_forbidden_pin_is_rejected_before_any_tck_edge()
    {
        Rig r = SingleTap();
        byte[] bad = r.BenchGraph.BuildSafeBsrFrame();
        Ok(r.BenchGraph.ApplyPinDrive(bad, "PWR_EN", true, PinSafetyPolicy.Empty));

        JtagError error = Err(await r.Session.ShiftExtestBatchAsync(
            r.Chain, 0, [LoopFrame(r.BenchGraph, true), bad], new PinSafetyPolicy(["PWR_EN"]), CancellationToken.None));

        Assert.IsType<JtagError.SafetyViolation>(error);
        Assert.Equal(0, r.Trace.BatchCount);
        Assert.Equal(0, r.Transport.BatchCount);
        Assert.Equal(-1, r.Session.ArmedTap);
        Assert.Empty(r.Bench.ExecutedInstructions);
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public async Task Malformed_batch_requests_are_validation_errors_without_hardware_access()
    {
        Rig r = SingleTap();

        Assert.IsType<JtagError.Validation>(Err(await r.Session.ShiftExtestBatchAsync(r.Chain, 0, [], PinSafetyPolicy.Empty, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await r.Session.ShiftExtestBatchAsync(r.Chain, 0, [new byte[1]], PinSafetyPolicy.Empty, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await r.Session.ShiftExtestBatchAsync(r.Chain, 5, [new byte[3]], PinSafetyPolicy.Empty, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await r.Session.SampleAsync(ThreeTap().Chain, 1, CancellationToken.None)));
        Assert.Equal(0, r.Trace.BatchCount);
    }

    /// <verifies id="JF-RAIL-002"/>
    [Fact]
    public async Task Transport_fault_during_extest_batch_reports_unknown_outcome_and_releases_the_pins()
    {
        Rig r = SingleTap();
        Ok(await r.Session.EnterExtestSafeAsync(r.Chain, 0, CancellationToken.None));
        r.Transport.FailOnBatchNumber = r.Transport.BatchCount + 1;

        JtagError error = Err(await r.Session.ShiftExtestBatchAsync(
            r.Chain, 0, [LoopFrame(r.BenchGraph, true)], PinSafetyPolicy.Empty, CancellationToken.None));

        var unknown = Assert.IsType<JtagError.OutcomeUnknown>(error);
        Assert.True(unknown.Report.SafeStateAttempted);
        Assert.True(unknown.Report.SafeStateConfirmed);
        Assert.Contains("replay", unknown.Report.Guidance);
        Assert.Equal(-1, r.Session.ArmedTap);
        Assert.Equal("IDCODE", r.Bench.CurrentInstructionName);
        Assert.Null(r.Bench.DrivenLevel("LOOP_A"));
    }

    /// <verifies id="JF-RAIL-002"/>
    [Fact]
    public async Task Transport_fault_while_arming_is_also_an_unknown_outcome()
    {
        Rig r = SingleTap();
        r.Transport.FailOnBatchNumber = 1;

        JtagError error = Err(await r.Session.EnterExtestSafeAsync(r.Chain, 0, CancellationToken.None));

        Assert.IsType<JtagError.OutcomeUnknown>(error);
        Assert.Equal(-1, r.Session.ArmedTap);
    }

    /// <verifies id="JF-RAIL-002"/>
    [Fact]
    public async Task Cancellation_is_reported_for_reads_and_as_unknown_outcome_for_writes()
    {
        Rig r = SingleTap();
        var cancelled = new CancellationToken(canceled: true);

        Assert.IsType<JtagError.Cancelled>(Err(await r.Session.SampleAsync(r.Chain, 0, cancelled)));
        Assert.IsType<JtagError.Cancelled>(Err(await r.Session.DiscoverAsync(r.Catalog, cancelled)));
        Assert.IsType<JtagError.OutcomeUnknown>(Err(await r.Session.EnterExtestSafeAsync(r.Chain, 0, cancelled)));
        Assert.Equal(-1, r.Session.ArmedTap);
    }

    /// <verifies id="JF-SAFE-001"/>
    [Fact]
    public async Task Release_returns_the_chain_to_idcode_and_stops_driving()
    {
        Rig r = SingleTap();
        Ok(await r.Session.EnterExtestSafeAsync(r.Chain, 0, CancellationToken.None));
        Ok(await r.Session.ShiftExtestBatchAsync(r.Chain, 0, [LoopFrame(r.BenchGraph, true)], PinSafetyPolicy.Empty, CancellationToken.None));
        Assert.True(r.Bench.DrivenLevel("LOOP_A"));

        Ok(await r.Session.ReleaseToSafeBypassAsync(CancellationToken.None));

        Assert.Equal(-1, r.Session.ArmedTap);
        Assert.Equal("IDCODE", r.Bench.CurrentInstructionName);
        Assert.Null(r.Bench.DrivenLevel("LOOP_A"));
    }

    /// <verifies id="JF-TAP-002"/>
    [Fact]
    public async Task Wire_trace_records_ops_and_shifted_bits()
    {
        Rig r = SingleTap();

        Ok(await r.Session.SampleAsync(r.Chain, 0, CancellationToken.None));

        WireTraceEntry e = Assert.Single(r.Trace.Entries);
        Assert.Equal(1, e.Sequence);
        Assert.True(e.Succeeded);
        Assert.Equal(8 + 18, e.ShiftedBits);
        Assert.True(e.OpCount >= 2);
    }

    /// <verifies id="JF-SIM-001"/>
    [Fact]
    public void Bench_factory_builds_a_tang_primer_like_single_device_with_loopback()
    {
        var transport = BoundaryScanSimulatedTransport.CreateTangPrimer20kBench();

        SimulatedBsdlTap tap = Assert.Single(transport.Taps);
        Assert.Equal(BenchId, tap.IdCode);
        Assert.Equal(8, tap.IrWidth);
        Assert.Equal("IDCODE", tap.CurrentInstructionName);
        Assert.Equal(FpgaLoader.Abstractions.QualificationLevel.Simulated, transport.Capabilities.Qualification);
    }
}
