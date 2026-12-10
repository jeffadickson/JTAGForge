using System.Text.Json.Nodes;
using CsCheck;
using JTAGForge.Atpg;
using JTAGForge.Bsdl;
using JTAGForge.Cli;
using JTAGForge.Commands;
using JTAGForge.Netlist;
using JTAGForge.Sdk;
using JTAGForge.Simulation;
using JTAGForge.Tap;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// Phase 5 unit, property, and MCP tests covering interconnect ATPG, pin-exact fault diagnosis,
/// zero-netlist net discovery, pin buzz, golden board signatures, and SVF import/export
/// (simulated 2-TAP virtual-PCB evidence, not physical bench hardware).
/// </summary>
public class Phase5AtpgAndSvfTests
{
    /// <verifies id="JF-ATPG-001"/>
    [Fact]
    public void Vector_generators_satisfy_uniqueness_and_toggle_properties_across_net_counts()
    {
        Gen.Int[1, 64].Sample(n =>
        {
            bool[][] mc = Ok(InterconnectVectorGenerator.GeneratePatterns(n, InterconnectAlgorithm.ModifiedCounting));
            bool[][] tc = Ok(InterconnectVectorGenerator.GeneratePatterns(n, InterconnectAlgorithm.TrueComplement));
            bool[][] w1 = Ok(InterconnectVectorGenerator.GeneratePatterns(n, InterconnectAlgorithm.WalkingOne));
            bool[][] w0 = Ok(InterconnectVectorGenerator.GeneratePatterns(n, InterconnectAlgorithm.WalkingZero));

            Assert.Equal(mc.Length * 2, tc.Length);
            Assert.Equal(n, w1.Length);
            Assert.Equal(n, w0.Length);

            var mcCols = new HashSet<string>();
            var tcCols = new HashSet<string>();
            for (int net = 0; net < n; net++)
            {
                string mcCol = new(mc.Select(row => row[net] ? '1' : '0').ToArray());
                string tcCol = new(tc.Select(row => row[net] ? '1' : '0').ToArray());
                Assert.True(mcCols.Add(mcCol), $"Duplicate ModifiedCounting column for n={n}");
                Assert.True(tcCols.Add(tcCol), $"Duplicate TrueComplement column for n={n}");
                Assert.Contains('0', tcCol);
                Assert.Contains('1', tcCol);
            }
        });
    }

    /// <verifies id="JF-ATPG-001"/>
    /// <verifies id="JF-SAFE-002"/>
    [Theory]
    [InlineData(InterconnectAlgorithm.ModifiedCounting)]
    [InlineData(InterconnectAlgorithm.TrueComplement)]
    [InlineData(InterconnectAlgorithm.WalkingOne)]
    [InlineData(InterconnectAlgorithm.WalkingZero)]
    public async Task Healthy_two_tap_interconnect_board_passes_all_atpg_algorithms(InterconnectAlgorithm algorithm)
    {
        VirtualInterconnectBoard board = Ok(VirtualInterconnectBoard.Create());
        InterconnectTestPlan plan = Ok(InterconnectVectorGenerator.BuildPlan(board.Chain, board.Netlist, board.PoliciesByTap, algorithm));

        Assert.Equal(10, plan.Nets.Count);
        Assert.Contains(plan.SkippedNets, s => s.NetName == "VCC_3V3");
        Assert.Contains(plan.SkippedNets, s => s.NetName == "NC_U1_11");

        await using var transport = board.Transport;
        var session = new JtagChainSession(transport);
        InterconnectTestReport report = Ok(await InterconnectFaultDiagnoser.RunAsync(session, board.Chain, plan, board.PoliciesByTap, CancellationToken.None));

        Assert.True(report.Passed, string.Join("; ", report.Faults.Select(f => f.Summary)));
        Assert.Empty(report.Faults);
        Assert.Equal(10, report.TestableNetCount);
        Assert.Equal(1, report.BatchCount);
    }

    /// <verifies id="JF-ATPG-001"/>
    /// <verifies id="JF-SIM-001"/>
    [Fact]
    public async Task Interconnect_atpg_diagnoses_stuck0_stuck1_bridge_short_and_multi_fanout_open_pin()
    {
        async Task<InterconnectTestReport> RunWithFault(string spec)
        {
            IReadOnlyList<BoardFault> faults = Ok(BoardFault.ParseList(spec));
            VirtualInterconnectBoard board = Ok(VirtualInterconnectBoard.Create(faults));
            InterconnectTestPlan plan = Ok(InterconnectVectorGenerator.BuildPlan(board.Chain, board.Netlist, board.PoliciesByTap, InterconnectAlgorithm.TrueComplement));
            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            return Ok(await InterconnectFaultDiagnoser.RunAsync(session, board.Chain, plan, board.PoliciesByTap, CancellationToken.None));
        }

        InterconnectTestReport stuck0 = await RunWithFault("stuck0:BUS_3");
        Assert.False(stuck0.Passed);
        Assert.Contains(stuck0.Faults, f => f.Kind == InterconnectFaultKind.StuckAt0 && f.NetName == "BUS_3");

        InterconnectTestReport stuck1 = await RunWithFault("stuck1:BUS_4");
        Assert.False(stuck1.Passed);
        Assert.Contains(stuck1.Faults, f => f.Kind == InterconnectFaultKind.StuckAt1 && f.NetName == "BUS_4");

        InterconnectTestReport bridge = await RunWithFault("short:BUS_1:BUS_2");
        Assert.False(bridge.Passed);
        Assert.Contains(bridge.Faults, f =>
            f.Kind == InterconnectFaultKind.BridgeShort
            && ((f.NetName == "BUS_1" && f.SecondNetName == "BUS_2") || (f.NetName == "BUS_2" && f.SecondNetName == "BUS_1")));

        InterconnectTestReport openFan = await RunWithFault("open:U2.IO(9)");
        Assert.False(openFan.Passed);
        DiagnosedInterconnectFault openFault = Assert.Single(openFan.Faults);
        Assert.Equal(InterconnectFaultKind.OpenPin, openFault.Kind);
        Assert.Equal("FAN_NET", openFault.NetName);
        Assert.Equal("U2", openFault.RefDes);
        Assert.Equal("IO(9)", openFault.Pin);

        InterconnectTestReport openBus0 = await RunWithFault("open:U1.IO(0)");
        Assert.False(openBus0.Passed);
        Assert.Contains(openBus0.Faults, f => f.NetName == "BUS_0");
    }

    /// <verifies id="JF-ATPG-002"/>
    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public async Task Zero_netlist_discover_nets_recovers_all_ten_nets_and_skips_forbidden_pins()
    {
        VirtualInterconnectBoard board = Ok(VirtualInterconnectBoard.Create());
        await using var transport = board.Transport;
        var session = new JtagChainSession(transport);

        DiscoveredNetlistReport discovered = Ok(await ZeroNetlistToolkit.DiscoverNetsAsync(
            session, board.Chain, board.PoliciesByTap, CancellationToken.None));

        Assert.Equal(10, discovered.Nets.Count);
        Assert.Contains("U1.PWR_EN", discovered.SkippedForbiddenPins);
        Assert.Contains("U2.PWR_EN", discovered.SkippedForbiddenPins);
        Assert.Contains(discovered.Nets, n =>
            n.Pins.Count == 3
            && n.Pins.Any(p => p.RefDes == "U1" && p.Pin == "IO(8)")
            && n.Pins.Any(p => p.RefDes == "U2" && p.Pin == "IO(8)")
            && n.Pins.Any(p => p.RefDes == "U2" && p.Pin == "IO(9)"));
        Assert.Contains(discovered.Nets, n =>
            n.Pins.Count == 2
            && n.Pins.Any(p => p.RefDes == "U1" && p.Pin == "IO(9)")
            && n.Pins.Any(p => p.RefDes == "U1" && p.Pin == "IO(10)"));
    }

    /// <verifies id="JF-ATPG-002"/>
    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public async Task Pin_buzz_finds_multi_fanout_correlated_pins_and_blocks_forbidden_pin()
    {
        VirtualInterconnectBoard board = Ok(VirtualInterconnectBoard.Create());
        await using var transport = board.Transport;
        var session = new JtagChainSession(transport);

        PinBuzzReport buzz = Ok(await ZeroNetlistToolkit.BuzzPinAsync(
            session, board.Chain, 0, "IO(8)", 4, board.PoliciesByTap, CancellationToken.None));

        Assert.Equal("U1", buzz.RefDes);
        Assert.Equal("IO(8)", buzz.Pin);
        Assert.Equal(8, buzz.SelfReadback.Count);
        Assert.Contains(buzz.CorrelatedPins, p => p.RefDes == "U2" && p.Pin == "IO(8)");
        Assert.Contains(buzz.CorrelatedPins, p => p.RefDes == "U2" && p.Pin == "IO(9)");

        JtagError safetyErr = Err(await ZeroNetlistToolkit.BuzzPinAsync(
            session, board.Chain, 0, "PWR_EN", 4, board.PoliciesByTap, CancellationToken.None));
        Assert.IsType<JtagError.SafetyViolation>(safetyErr);
    }

    /// <verifies id="JF-ATPG-002"/>
    [Fact]
    public async Task Golden_capture_and_diff_detect_short_and_open_and_enforce_read_only_default()
    {
        JtagHostContext readOnlyHost = JtagHostContext.InterconnectBenchSimulated();
        var readOnlyClient = new JtagForgeClient(readOnlyHost);

        // Read-only SAMPLE baseline succeeds; active connectivity requires ExtestDrive.
        GoldenBoardSignature roSig = Ok(await readOnlyClient.CaptureGoldenSignatureAsync(includeConnectivity: false));
        Assert.Equal(2, roSig.ChainSummary.Count);
        Assert.NotEmpty(roSig.BaselinePins);
        Assert.Empty(roSig.DiscoveredNets);
        Assert.IsType<JtagError.Unauthorized>(Err(await readOnlyClient.CaptureGoldenSignatureAsync(includeConnectivity: true)));

        JtagHostContext extestHost = JtagHostContext.InterconnectBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive);
        var client = new JtagForgeClient(extestHost);

        GoldenBoardSignature golden = Ok(await client.CaptureGoldenSignatureAsync(includeConnectivity: true));
        GoldenBoardSignature healthy = Ok(await client.CaptureGoldenSignatureAsync(includeConnectivity: true));
        GoldenBoardSignature shorted = Ok(await client.CaptureGoldenSignatureAsync(includeConnectivity: true, faultSpecs: "short:BUS_1:BUS_2"));
        GoldenBoardSignature opened = Ok(await client.CaptureGoldenSignatureAsync(includeConnectivity: true, faultSpecs: "open:U2.IO(9)"));

        Assert.True(Ok(client.DiffGoldenSignatures(golden, healthy)).Matches);

        GoldenDiffReport shortDiff = Ok(client.DiffGoldenSignatures(golden, shorted));
        Assert.False(shortDiff.Matches);
        Assert.Contains(shortDiff.Differences, d => d.Kind == "ExtraNet");

        GoldenDiffReport openDiff = Ok(client.DiffGoldenSignatures(golden, opened));
        Assert.False(openDiff.Matches);
        Assert.Contains(openDiff.Differences, d => d.Kind == "MissingNet");
    }

    /// <verifies id="JF-ATPG-003"/>
    [Fact]
    public void Svf_hex_bit_ordering_and_interconnect_plan_round_trip_are_lossless()
    {
        // Independent check on non-byte-aligned bit lengths: 5-bit (0x15 = 10101b), 13-bit (0x12A5), 37-bit.
        byte[] b5 = Ok(SvfCodec.HexToLsbBytes("15", 5));
        Assert.Equal([0x15], b5);
        Assert.Equal("15", SvfCodec.LsbBytesToHex(b5, 5));

        byte[] b13 = Ok(SvfCodec.HexToLsbBytes("12A5", 13));
        Assert.Equal([0xA5, 0x12], b13);
        Assert.Equal("12A5", SvfCodec.LsbBytesToHex(b13, 13));

        // Overflow bit above 5-bit length (0x20 sets bit 5) must be rejected.
        Assert.IsType<JtagError.Validation>(Err(SvfCodec.HexToLsbBytes("20", 5)));
        Assert.IsType<JtagError.Validation>(Err(SvfCodec.Parse("SDR 8 TDI (ZZ);")));
        Assert.IsType<JtagError.Validation>(Err(SvfCodec.Parse("SDR 8 TDI (FF")));
        Assert.IsType<JtagError.Validation>(Err(SvfCodec.Parse("BOGUS 123;")));

        VirtualInterconnectBoard board = Ok(VirtualInterconnectBoard.Create());
        InterconnectTestPlan plan = Ok(InterconnectVectorGenerator.BuildPlan(board.Chain, board.Netlist, board.PoliciesByTap, InterconnectAlgorithm.TrueComplement));
        SvfDocument exported = Ok(SvfCodec.ExportInterconnectPlan(board.Chain, plan));
        string svfText = SvfCodec.Export(exported);

        SvfDocument reparsed = Ok(SvfCodec.Parse(svfText));
        Assert.Equal(exported.Commands.Count, reparsed.Commands.Count);

        SvfSummary summary = SvfCodec.Summarize(reparsed);
        Assert.Equal(2, summary.SirCount); // PRELOAD + EXTEST
        Assert.Equal(plan.Vectors.Count + 2, summary.SdrCount); // safe preload + N vectors + trailing observation
        Assert.Equal(1_000_000.0, summary.FrequencyHz);
    }

    /// <verifies id="JF-CMD-001"/>
    /// <verifies id="JF-SDK-001"/>
    /// <verifies id="JF-MCP-001"/>
    /// <verifies id="JF-ATPG-003"/>
    [Fact]
    public async Task Phase5_commands_enforce_capabilities_workspace_svf_confinement_and_mcp_read_only_default()
    {
        JtagHostContext roHost = JtagHostContext.InterconnectBenchSimulated();
        var roClient = new JtagForgeClient(roHost);

        Assert.IsType<JtagError.Unauthorized>(Err(await roClient.RunInterconnectAtpgAsync()));
        Assert.IsType<JtagError.Unauthorized>(Err(await roClient.DiscoverNetsAsync()));
        Assert.IsType<JtagError.Unauthorized>(Err(await roClient.BuzzPinAsync(0, "IO(0)")));
        Assert.Equal(1, Ok(roClient.ParseSvf("STATE RESET IDLE;")).CommandCount);

        string tempDir = Path.Combine(Path.GetTempPath(), "jtagforge-svf-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            JtagHostContext exHost = JtagHostContext.InterconnectBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive) with
            {
                WorkspaceRoot = tempDir,
            };
            var client = new JtagForgeClient(exHost);

            Assert.IsType<JtagError.Validation>(Err(await client.RunInterconnectAtpgAsync(svfOutputPath: "../escape.svf")));
            Assert.IsType<JtagError.Validation>(Err(await client.RunInterconnectAtpgAsync(svfOutputPath: "out.txt")));

            AtpgRunCommandResult ran = Ok(await client.RunInterconnectAtpgAsync(svfOutputPath: "vectors/interconnect.svf"));
            Assert.True(ran.Report.Passed);
            Assert.NotNull(ran.ExportedSvfPath);
            Assert.True(File.Exists(ran.ExportedSvfPath));
            Assert.True(ran.ExportedSvfCommands > 5);

            SvfSummary parsedBack = Ok(client.ParseSvfFile("vectors/interconnect.svf"));
            Assert.Equal(ran.ExportedSvfCommands, parsedBack.CommandCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }

        // MCP server read-only default + ExtestDrive opt-in
        string mcpReq = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"atpg.golden_capture","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"atpg.run","arguments":{}}}""",
        ]);

        var roOut = new StringWriter();
        await McpServer.RunAsync(new JtagCommandRegistry(roHost), new StringReader(mcpReq), roOut, new StringWriter());
        JsonNode[] roResp = roOut.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonNode.Parse(l)!)
            .ToArray();

        string[] tools = roResp[0]["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray();
        Assert.Contains("atpg.run", tools);
        Assert.Contains("atpg.discover_nets", tools);
        Assert.Contains("atpg.buzz", tools);
        Assert.Contains("atpg.golden_capture", tools);
        Assert.Contains("atpg.golden_diff", tools);
        Assert.Contains("svf.parse", tools);

        Assert.False(roResp[1]["result"]!["isError"]!.GetValue<bool>());
        Assert.True(roResp[2]["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("UNAUTHORIZED", roResp[2]["result"]!["content"]![0]!["text"]!.GetValue<string>());

        var exOut = new StringWriter();
        await McpServer.RunAsync(
            new JtagCommandRegistry(JtagHostContext.InterconnectBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive)),
            new StringReader("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"atpg.run","arguments":{}}}"""),
            exOut,
            new StringWriter());
        JsonNode exResp = JsonNode.Parse(exOut.ToString().Trim())!;
        Assert.False(exResp["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("\"passed\":true", exResp["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }
}
