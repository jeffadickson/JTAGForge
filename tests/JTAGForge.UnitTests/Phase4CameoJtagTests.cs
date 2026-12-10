using System.Text.Json.Nodes;
using Cameo.Fst;
using JTAGForge.CameoJtag;
using JTAGForge.Cli;
using JTAGForge.Commands;
using JTAGForge.Sdk;
using JTAGForge.Simulation;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// Phase 4 tests for Cameo-JTAG bus/device bindings, SharpUnits compile-time dimension checking,
/// declarative annotations, hermetic simulated preflight, and CLI/SDK/MCP execution
/// (simulated virtual-PCB evidence, not physical bench hardware).
/// </summary>
public class Phase4CameoJtagTests
{
    private static string LoadCopperBringupScript() =>
        File.ReadAllText(FixturePath("copper_bringup.cameo"));

    /// <verifies id="JF-LANG-001"/>
    /// <verifies id="JF-LANG-002"/>
    /// <verifies id="JF-DEV-001"/>
    /// <verifies id="JF-DEV-002"/>
    /// <verifies id="JF-DEV-003"/>
    [Fact]
    public void Cameo_script_executes_full_copper_bringup_against_virtual_pcb_with_units_and_annotations()
    {
        string source = LoadCopperBringupScript();

        CameoExecutionReport report = Ok(CameoJtagEngine.PreflightSimulated(source, "copper_bringup.cameo"));

        Assert.True(report.IsSimulated);
        Assert.True(report.AllAssertionsPassed, string.Join("; ", report.Assertions.Where(a => !a.Passed).Select(a => $"{a.Name}: {a.Detail}")));
        Assert.True(report.Assertions.Count >= 10);
        Assert.True(report.HardwareBatchCount > 0);
        Assert.Equal(["NOR:OK", "ONFI:OK", "I2C:OK"], report.Values);

        Assert.Equal("copper-bench", report.Annotations.Board);
        Assert.Contains("PWR_EN", report.Annotations.ForbiddenPins);
        Assert.Contains("M1", report.Annotations.ForbiddenPins);
        Assert.Equal(4, report.Annotations.Tests.Count);
        Assert.Contains("JF-DEV-002", report.Annotations.Requirements);
        Assert.Contains("JF-DEV-003", report.Annotations.Requirements);
    }

    /// <verifies id="JF-LANG-001"/>
    /// <verifies id="JF-LANG-002"/>
    [Fact]
    public void Cameo_script_sharpunits_dimension_mismatch_fails_at_static_type_check_with_zero_batches()
    {
        // Passing Voltage (3.3V) where Frequency (Hz) is required must fail static type checking.
        const string badUnits = """
            let t = jtag.configure_timing(3.3V, 10MHz, 250ms)
            return t.isOk()
            """;

        JtagError err = Err(CameoJtagEngine.PreflightSimulated(badUnits, "bad_units.cameo"));
        Assert.IsType<JtagError.Validation>(err);
    }

    /// <verifies id="JF-SAFE-002"/>
    /// <verifies id="JF-LANG-001"/>
    [Fact]
    public void Cameo_safety_annotation_and_forbid_pin_block_driving_even_before_extest()
    {
        const string script = """
            @safety(forbid = "CS_N")
            let spi1 = jtag.spi("CS_N", "SCK", "MOSI", "MISO")
            let code1 = match spi1 {
                Ok(_) => "UNEXPECTED_OK",
                Err(e) => e.code
            }
            jtag.forbid_pin("I2C_SCL")
            let i2c1 = jtag.i2c("I2C_SCL", "I2C_SDA")
            let code2 = match i2c1 {
                Ok(_) => "UNEXPECTED_OK",
                Err(e) => e.code
            }
            let netJson = "{\"board\":\"b\",\"components\":[{\"refdes\":\"U1\",\"part\":\"FPGA\"}],\"nets\":[{\"name\":\"VCC_3V3\",\"pins\":[\"U1.NAND_WE_N\"]}]}"
            let ns = jtag.check_netlist_safety("pcbforge", netJson, "U1")
            let allowedAfterNetlist = jtag.is_pin_allowed("NAND_WE_N")
            return code1, code2, ns.isOk(), allowedAfterNetlist
            """;

        CameoExecutionReport report = Ok(CameoJtagEngine.PreflightSimulated(script, "safety.cameo"));

        Assert.Equal(["SAFETY_VIOLATION", "SAFETY_VIOLATION", "true", "false"], report.Values);
        Assert.Equal(0, report.HardwareBatchCount);
    }

    /// <verifies id="JF-SIM-001"/>
    /// <verifies id="JF-DEV-002"/>
    [Fact]
    public void Cameo_script_catches_injected_copper_fault_and_surfaces_structured_result_err()
    {
        string source = LoadCopperBringupScript();
        IReadOnlyList<BoardFault> faults = Ok(BoardFault.ParseList("short:MOSI:SCK"));

        CameoExecutionReport report = Ok(CameoJtagEngine.PreflightSimulated(source, "copper_bringup.cameo", faults: faults));

        Assert.False(report.AllAssertionsPassed);
        Assert.Equal("NOR:ERR:DEVICE_MISMATCH", report.Values[0]);
        Assert.Equal("ONFI:OK", report.Values[1]);
        Assert.Equal("I2C:OK", report.Values[2]);
    }

    /// <verifies id="JF-MCP-001"/>
    /// <verifies id="JF-SDK-001"/>
    /// <verifies id="JF-OBS-002"/>
    [Fact]
    public void Cameo_run_command_enforces_extest_capability_and_workspace_fst_confinement()
    {
        string source = LoadCopperBringupScript();
        JtagHostContext readOnlyHost = JtagHostContext.CopperBenchSimulated();
        var readOnlyClient = new JtagForgeClient(readOnlyHost);

        // Read-only host rejects cameo.run, but allows hermetic simulated preflight.
        Assert.IsType<JtagError.Unauthorized>(Err(readOnlyClient.RunCameoScript(source, "copper_bringup.cameo")));
        CameoExecutionReport preflight = Ok(readOnlyClient.PreflightSimulated(source, "copper_bringup.cameo"));
        Assert.True(preflight.AllAssertionsPassed);

        string tempDir = Path.Combine(Path.GetTempPath(), "jtagforge-cameo-fst-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            JtagHostContext extestHost = JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive) with
            {
                WorkspaceRoot = tempDir,
            };
            var client = new JtagForgeClient(extestHost);

            Assert.IsType<JtagError.Validation>(Err(client.RunCameoScript(source, "copper_bringup.cameo", fstPath: "../escape.fst")));
            Assert.IsType<JtagError.Validation>(Err(client.RunCameoScript(source, "copper_bringup.cameo", fstPath: "bad.vcd")));

            CameoExecutionReport ran = Ok(client.RunCameoScript(source, "copper_bringup.cameo", fstPath: "wave/bringup.fst"));
            Assert.True(ran.AllAssertionsPassed);
            Assert.NotNull(ran.Waveform);
            Assert.True(File.Exists(ran.Waveform.Path));

            using var reader = new FstReader(ran.Waveform.Path);
            Assert.NotNull(reader.Find("cameo_jtag.SCK"));
            Assert.NotNull(reader.Find("cameo_jtag.MISO"));

            // Non-simulated host rejects fault injection.
            JtagHostContext hwHost = extestHost with { ProbeEndpoint = "ftdi://0" };
            var hwClient = new JtagForgeClient(hwHost);
            Assert.IsType<JtagError.Validation>(Err(hwClient.RunCameoScript(source, "copper_bringup.cameo", faultSpecs: "open:MISO")));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <verifies id="JF-MCP-001"/>
    /// <verifies id="JF-LANG-002"/>
    [Fact]
    public async Task Mcp_server_exposes_cameo_run_and_keeps_read_only_default()
    {
        const string miniScript = """
            let spi = jtag.spi("CS_N", "SCK", "MOSI", "MISO")
            let ok = match spi {
                Ok(bus) => bus.verify_nor(0xEF, 0x40, 0x16).isOk(),
                Err(_) => false
            }
            return ok
            """;

        string preflightCall = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "cameo.preflight",
                ["arguments"] = new JsonObject
                {
                    ["source"] = miniScript,
                    ["fileName"] = "mini.cameo",
                    ["simulate"] = "true",
                },
            },
        }.ToJsonString();

        string runCall = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "cameo.run",
                ["arguments"] = new JsonObject
                {
                    ["source"] = miniScript,
                    ["fileName"] = "mini.cameo",
                },
            },
        }.ToJsonString();

        string readOnlySession = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            preflightCall,
            runCall,
        ]);

        var roOut = new StringWriter();
        var roErr = new StringWriter();
        int rc1 = await McpServer.RunAsync(
            new JtagCommandRegistry(JtagHostContext.CopperBenchSimulated()),
            new StringReader(readOnlySession),
            roOut,
            roErr);
        Assert.Equal(0, rc1);

        JsonNode[] roResponses = roOut.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonNode.Parse(l)!)
            .ToArray();
        Assert.Equal(3, roResponses.Length);

        string[] tools = roResponses[0]["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>())
            .ToArray();
        Assert.Contains("cameo.run", tools);

        Assert.False(roResponses[1]["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("\"true\"", roResponses[1]["result"]!["content"]![0]!["text"]!.GetValue<string>());

        Assert.True(roResponses[2]["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("UNAUTHORIZED", roResponses[2]["result"]!["content"]![0]!["text"]!.GetValue<string>());

        var exOut = new StringWriter();
        var exErr = new StringWriter();
        int rc2 = await McpServer.RunAsync(
            new JtagCommandRegistry(JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive)),
            new StringReader(runCall),
            exOut,
            exErr);
        Assert.Equal(0, rc2);

        JsonNode exResp = JsonNode.Parse(exOut.ToString().Trim())!;
        Assert.False(exResp["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("\"true\"", exResp["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    /// <verifies id="JF-LANG-001"/>
    [Fact]
    public void Type_prelude_resource_is_non_empty_and_declares_core_jtag_api()
    {
        string prelude = CameoJtagEngine.GetTypePrelude();

        Assert.Contains("global jtag: JtagHost", prelude);
        Assert.Contains("configure_timing", prelude);
        Assert.Contains("verify_nor", prelude);
        Assert.Contains("verify_onfi", prelude);
        Assert.Contains("scan:", prelude);
    }
}
