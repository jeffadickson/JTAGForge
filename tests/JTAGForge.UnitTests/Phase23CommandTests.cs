using System.Text.Json.Nodes;
using Cameo.Fst;
using JTAGForge.Cli;
using JTAGForge.Commands;
using JTAGForge.Devices;
using JTAGForge.Netlist;
using JTAGForge.Sdk;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// Command-layer, SDK, and MCP tests for Phase 2 &amp; 3 netlist safety and copper verification commands
/// (simulated virtual-PCB evidence, not bench hardware).
/// </summary>
public class Phase23CommandTests
{
    private const string SamplePcbForgeJson = """
        {
          "board": "test-board",
          "components": [
            { "refdes": "U1", "part": "FPGA", "package": "PG256" },
            { "refdes": "U2", "part": "W25Q32", "package": "SOIC8" }
          ],
          "nets": [
            { "name": "VCC_3V3", "pins": ["U1.A1", "U2.8"] },
            { "name": "GND", "pins": ["U1.A2", "U2.4"] },
            { "name": "SPI_SCK", "pins": ["U1.L16", "U2.6"] }
          ]
        }
        """;

    private const string SampleIpc356 =
        "317VCC_3V3          U1    -A1\n" +
        "327GND              U1    -A2\n" +
        "327SPI_SCK          U1    -L16\n";

    private const string SampleKiCad = """
        (export
          (components
            (comp (ref U1) (value FPGA) (footprint PG256)))
          (nets
            (net (code 1) (name /pwr/+3V3) (node (ref U1) (pin A1)))
            (net (code 2) (name /pwr/GND) (node (ref U1) (pin A2)))
            (net (code 3) (name SPI_SCK) (node (ref U1) (pin L16)))))
        """;

    /// <verifies id="JF-MCP-001"/>
    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public async Task Read_only_host_rejects_all_copper_commands_with_unauthorized()
    {
        JtagHostContext readOnlyHost = JtagHostContext.CopperBenchSimulated();
        var registry = new JtagCommandRegistry(readOnlyHost);
        var client = new JtagForgeClient(readOnlyHost);

        Assert.IsType<JtagError.Unauthorized>(Err(await client.VerifySpiNorAsync()));
        Assert.IsType<JtagError.Unauthorized>(Err(await client.VerifySpiNandAsync()));
        Assert.IsType<JtagError.Unauthorized>(Err(await client.VerifyOnfiNandAsync()));
        Assert.IsType<JtagError.Unauthorized>(Err(await client.ScanI2cAsync()));

        var empty = new Dictionary<string, string>();
        Assert.IsType<JtagError.Unauthorized>(Err(await registry.InvokeAsync("copper.verify_spi_nor", empty)));
        Assert.IsType<JtagError.Unauthorized>(Err(await registry.InvokeAsync("copper.verify_spi_nand", empty)));
        Assert.IsType<JtagError.Unauthorized>(Err(await registry.InvokeAsync("copper.verify_onfi_nand", empty)));
        Assert.IsType<JtagError.Unauthorized>(Err(await registry.InvokeAsync("copper.scan_i2c", empty)));
    }

    /// <verifies id="JF-SDK-001"/>
    /// <verifies id="JF-DEV-001"/>
    /// <verifies id="JF-DEV-002"/>
    /// <verifies id="JF-DEV-003"/>
    [Fact]
    public async Task Extest_granted_host_verifies_spi_nor_spi_nand_onfi_nand_and_i2c_through_sdk()
    {
        JtagHostContext host = JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive);
        var client = new JtagForgeClient(host);

        SpiNorCopperCommandResult nor = Ok(await client.VerifySpiNorAsync());
        Assert.Equal((byte)0xEF, nor.Report.ManufacturerId);
        Assert.Equal((byte)0x40, nor.Report.MemoryType);
        Assert.Equal((byte)0x16, nor.Report.CapacityCode);
        Assert.True(nor.Report.SfdpValid);
        Assert.Null(nor.Waveform);

        SpiNandCopperReport spiNand = Ok(await client.VerifySpiNandAsync());
        Assert.Equal((byte)0xEF, spiNand.ManufacturerId);
        Assert.Equal((byte)0xAA, spiNand.DeviceId);

        OnfiNandCopperReport onfi = Ok(await client.VerifyOnfiNandAsync());
        Assert.Equal("ONFI", onfi.OnfiSignature);
        Assert.Equal((byte)0x2C, onfi.ManufacturerId);
        Assert.Equal((byte)0xF1, onfi.DeviceId);
        Assert.True(onfi.ParameterPageCrcValid);

        I2cScanReport i2c = Ok(await client.ScanI2cAsync());
        Assert.Equal(new byte[] { 0x50 }, i2c.FoundAddresses);
        Assert.True(i2c.SclHighIdle);
        Assert.True(i2c.SdaHighIdle);
    }

    /// <verifies id="JF-SIM-001"/>
    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public async Task Copper_command_catches_injected_fault_and_rejects_fault_injection_on_non_simulated_host()
    {
        JtagHostContext simHost = JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive);
        var simClient = new JtagForgeClient(simHost);

        JtagError mismatch = Err(await simClient.VerifySpiNorAsync(faultSpecs: "short:MOSI:SCK"));
        Assert.IsType<JtagError.DeviceMismatch>(mismatch);

        JtagHostContext hardwareLikeHost = simHost with { ProbeEndpoint = "ftdi://0" };
        var hwClient = new JtagForgeClient(hardwareLikeHost);

        JtagError rejected = Err(await hwClient.VerifySpiNorAsync(faultSpecs: "short:MOSI:SCK"));
        Assert.IsType<JtagError.Validation>(rejected);
        Assert.Contains("simulated", rejected.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <verifies id="JF-OBS-002"/>
    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public async Task Spi_nor_fst_export_enforces_workspace_root_and_writes_readable_fst()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "jtagforge-fst-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            JtagHostContext host = JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive) with
            {
                WorkspaceRoot = tempDir,
            };
            var client = new JtagForgeClient(host);

            Assert.IsType<JtagError.Validation>(Err(await client.VerifySpiNorAsync(fstPath: "../escape.fst")));
            Assert.IsType<JtagError.Validation>(Err(await client.VerifySpiNorAsync(fstPath: "trace.vcd")));

            SpiNorCopperCommandResult result = Ok(await client.VerifySpiNorAsync(fstPath: "captures/spi_nor.fst"));
            Assert.NotNull(result.Waveform);
            Assert.True(File.Exists(result.Waveform.Path));
            Assert.True(result.Waveform.Signals >= 4);
            Assert.True(result.Waveform.Steps > 0);

            using var reader = new FstReader(result.Waveform.Path);
            Assert.NotNull(reader.Find("spi_nor.CS_N"));
            Assert.NotNull(reader.Find("spi_nor.SCK"));
            Assert.NotNull(reader.Find("spi_nor.MISO"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <verifies id="JF-SAFE-002"/>
    /// <verifies id="JF-CMD-001"/>
    [Theory]
    [InlineData("pcbforge", SamplePcbForgeJson)]
    [InlineData("ipc356", SampleIpc356)]
    [InlineData("kicad", SampleKiCad)]
    public void Netlist_safety_check_command_works_in_read_only_mode(string format, string source)
    {
        var client = new JtagForgeClient(JtagHostContext.ReadOnlySimulated);

        NetlistSafetyReport report = Ok(client.CheckNetlistSafety(format, source, "U1", ["EXTRA_PIN"]));

        Assert.Equal("U1", report.TargetRefDes);
        Assert.Contains("A1", report.LockedPins);
        Assert.Contains("A2", report.LockedPins);
        Assert.DoesNotContain("L16", report.LockedPins);
        Assert.Contains("EXTRA_PIN", report.Forbidden);
    }

    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public async Task Mcp_server_exposes_phase23_tools_and_enforces_read_only_default()
    {
        string netlistCall = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "netlist.safety_check",
                ["arguments"] = new JsonObject
                {
                    ["format"] = "pcbforge",
                    ["source"] = SamplePcbForgeJson,
                    ["refdes"] = "U1",
                },
            },
        }.ToJsonString();

        string readOnlySession = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            netlistCall,
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"copper.verify_spi_nor","arguments":{}}}""",
        ]);

        var readOnlyOut = new StringWriter();
        var readOnlyErr = new StringWriter();
        int rc1 = await McpServer.RunAsync(
            new JtagCommandRegistry(JtagHostContext.CopperBenchSimulated()),
            new StringReader(readOnlySession),
            readOnlyOut,
            readOnlyErr);
        Assert.Equal(0, rc1);

        JsonNode[] responses = readOnlyOut.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonNode.Parse(line)!)
            .ToArray();
        Assert.Equal(3, responses.Length);

        string[] toolNames = responses[0]["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>())
            .ToArray();
        Assert.Contains("netlist.safety_check", toolNames);
        Assert.Contains("copper.verify_spi_nor", toolNames);
        Assert.Contains("copper.verify_spi_nand", toolNames);
        Assert.Contains("copper.verify_onfi_nand", toolNames);
        Assert.Contains("copper.scan_i2c", toolNames);

        Assert.False(responses[1]["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("A1", responses[1]["result"]!["content"]![0]!["text"]!.GetValue<string>());

        Assert.True(responses[2]["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("UNAUTHORIZED", responses[2]["result"]!["content"]![0]!["text"]!.GetValue<string>());

        string extestSession = """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"copper.verify_spi_nor","arguments":{}}}""";
        var extestOut = new StringWriter();
        var extestErr = new StringWriter();
        int rc2 = await McpServer.RunAsync(
            new JtagCommandRegistry(JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive)),
            new StringReader(extestSession),
            extestOut,
            extestErr);
        Assert.Equal(0, rc2);

        JsonNode extestResp = JsonNode.Parse(extestOut.ToString().Trim())!;
        Assert.False(extestResp["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("\"sfdpValid\":true", extestResp["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }
}
