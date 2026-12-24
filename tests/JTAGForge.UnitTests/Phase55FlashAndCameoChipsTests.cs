using System.Text.Json.Nodes;
using JTAGForge.Buses;
using JTAGForge.CameoJtag;
using JTAGForge.Cli;
using JTAGForge.Commands;
using JTAGForge.Devices;
using JTAGForge.Sdk;
using JTAGForge.Simulation;
using JTAGForge.Tap;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// Phase 5.5 tests for SPI Mode 0–3 &amp; 3-wire SPI, generic GPIO bus, FlashWrite-gated SPI NOR/NAND
/// programming, TI ADC12S101 pure Cameo-JTAG chip module, and user-supplied workspace chip modules
/// (simulated virtual-PCB evidence, not physical bench hardware).
/// </summary>
public class Phase55FlashAndCameoChipsTests
{
    /// <verifies id="JF-DEV-002"/>
    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task Spi_nor_program_and_verify_erases_writes_cross_page_and_reads_back()
    {
        VirtualPcbBoard board = Ok(VirtualPcbBoard.CreateCopperBench());
        await using var transport = board.Transport;
        var session = new JtagChainSession(transport);
        BsdlSpiBus bus = Ok(BsdlSpiBus.Create(session, board.Chain, board.TapIndex, board.NorPins, board.SafetyPolicy));

        // 300 bytes starting at 0x0FF0 crosses both a 256-byte page boundary (0x1000) and a 4 KiB sector boundary (0x1000).
        byte[] payload = [.. Enumerable.Range(0, 300).Select(i => (byte)((i * 31 + 7) & 0xFF))];

        SpiNorProgramReport report = Ok(await SpiNorProgrammer.ProgramAndVerifyAsync(bus, 0x0FF0, payload, eraseSectors: true, CancellationToken.None));

        Assert.Equal(0x0FF0u, report.Address);
        Assert.Equal(300, report.BytesProgrammed);
        Assert.Equal(2, report.SectorsErased);
        Assert.Equal(3, report.PagesProgrammed);
        Assert.True(report.Verified);

        byte[] readBack = Ok(await SpiNorProgrammer.ReadAsync(bus, 0x0FF0, payload.Length, CancellationToken.None));
        Assert.Equal(payload, readBack);

        // Injected fault on MISO must fail verification.
        VirtualPcbBoard brokenBoard = Ok(VirtualPcbBoard.CreateCopperBench(Ok(BoardFault.ParseList("stuck0:MISO"))));
        await using var brokenTransport = brokenBoard.Transport;
        BsdlSpiBus brokenBus = Ok(BsdlSpiBus.Create(new JtagChainSession(brokenTransport), brokenBoard.Chain, brokenBoard.TapIndex, brokenBoard.NorPins, brokenBoard.SafetyPolicy));
        Assert.IsType<JtagError.DeviceMismatch>(Err(await SpiNorProgrammer.ProgramAndVerifyAsync(brokenBus, 0x0000, new byte[] { 0xDE, 0xAD }, true, CancellationToken.None)));
    }

    /// <verifies id="JF-DEV-002"/>
    [Fact]
    public async Task Spi_nand_program_page_and_verify_round_trips()
    {
        VirtualPcbBoard board = Ok(VirtualPcbBoard.CreateCopperBench());
        await using var transport = board.Transport;
        var session = new JtagChainSession(transport);
        BsdlSpiBus bus = Ok(BsdlSpiBus.Create(session, board.Chain, board.TapIndex, board.NandPins, board.SafetyPolicy));

        byte[] payload = [0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0];
        SpiNandProgramReport report = Ok(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, pageAddress: 2, columnAddress: 16, payload, eraseBlock: true, cancellationToken: CancellationToken.None));

        Assert.Equal(2u, report.PageAddress);
        Assert.Equal((ushort)16, report.ColumnAddress);
        Assert.Equal(payload.Length, report.BytesProgrammed);
        Assert.True(report.BlockErased);
        Assert.True(report.Verified);

        byte[] readBack = Ok(await SpiNandProgrammer.ReadPageAsync(bus, 2, 16, payload.Length, CancellationToken.None));
        Assert.Equal(payload, readBack);
    }

    /// <verifies id="JF-MCP-001"/>
    /// <verifies id="JF-DEV-002"/>
    [Fact]
    public async Task Flash_commands_and_cameo_program_nor_require_flash_write_capability()
    {
        JtagHostContext extestOnly = JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive);
        var extestClient = new JtagForgeClient(extestOnly);

        Assert.IsType<JtagError.Unauthorized>(Err(await extestClient.ProgramSpiNorAsync(0x1000, [0xDE, 0xAD, 0xBE, 0xEF])));
        Assert.IsType<JtagError.Unauthorized>(Err(await extestClient.ProgramSpiNandPageAsync(0, 0, [0xCA, 0xFE])));

        const string cameoProgramScript = """
            let spi = jtag.spi("CS_N", "SCK", "MOSI", "MISO")
            return match spi {
                Ok(bus) => match bus.program_nor(0x1000, { 0xDE, 0xAD, 0xBE, 0xEF }, true) {
                    Ok(r) => "OK:" .. tostring(r.bytesProgrammed),
                    Err(e) => "ERR:" .. e.code
                },
                Err(e) => "SPI:" .. e.code
            }
            """;

        CameoExecutionReport deniedCameo = Ok(extestClient.RunCameoScript(cameoProgramScript, "prog.cameo"));
        Assert.Equal(["ERR:UNAUTHORIZED"], deniedCameo.Values);

        JtagHostContext flashGranted = JtagHostContext.CopperBenchSimulated(
            JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite);
        var flashClient = new JtagForgeClient(flashGranted);

        SpiNorProgramReport norRep = Ok(await flashClient.ProgramSpiNorAsync(0x1000, [0xDE, 0xAD, 0xBE, 0xEF]));
        Assert.True(norRep.Verified);
        SpiNandProgramReport nandRep = Ok(await flashClient.ProgramSpiNandPageAsync(1, 0, [0xCA, 0xFE]));
        Assert.True(nandRep.Verified);

        CameoExecutionReport allowedCameo = Ok(flashClient.RunCameoScript(cameoProgramScript, "prog.cameo"));
        Assert.Equal(["OK:4"], allowedCameo.Values);

        // MCP enforces FlashWrite as well.
        const string mcpCall = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"flash.program_nor","arguments":{"address":"0x1000","hexData":"DEADBEEF"}}}""";
        var deniedOut = new StringWriter();
        await McpServer.RunAsync(new JtagCommandRegistry(extestOnly), new StringReader(mcpCall), deniedOut, new StringWriter());
        JsonNode deniedResp = JsonNode.Parse(deniedOut.ToString().Trim())!;
        Assert.True(deniedResp["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("UNAUTHORIZED", deniedResp["result"]!["content"]![0]!["text"]!.GetValue<string>());

        var okOut = new StringWriter();
        await McpServer.RunAsync(new JtagCommandRegistry(flashGranted), new StringReader(mcpCall), okOut, new StringWriter());
        JsonNode okResp = JsonNode.Parse(okOut.ToString().Trim())!;
        Assert.False(okResp["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("\"verified\":true", okResp["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    /// <verifies id="JF-LANG-001"/>
    /// <verifies id="JF-BUS-001"/>
    /// <verifies id="JF-SIM-001"/>
    [Fact]
    public void Adc12S101_cameo_chip_module_reads_3wire_mode3_adc_and_catches_copper_faults()
    {
        string source = File.ReadAllText(FixturePath("adc12s101_and_chips.cameo"));

        CameoExecutionReport healthy = Ok(CameoJtagEngine.PreflightSimulated(source, "adc12s101_and_chips.cameo"));
        Assert.True(healthy.AllAssertionsPassed, string.Join("; ", healthy.Assertions.Where(a => !a.Passed).Select(a => $"{a.Name}: {a.Detail}")));
        Assert.Equal(["ADC:2652", "EEPROM:OK", "NOR:OK"], healthy.Values);

        // Stuck-high SDATA violates the ADC12S101's 4 leading zero bits -> caught by pure Cameo chip driver!
        CameoExecutionReport stuckHi = Ok(CameoJtagEngine.PreflightSimulated(
            source, "adc12s101_and_chips.cameo", faults: Ok(BoardFault.ParseList("stuck1:ADC_SDATA"))));
        Assert.False(stuckHi.AllAssertionsPassed);
        Assert.Equal("ADC:ERR:DEVICE_MISMATCH", stuckHi.Values[0]);

        // Open SCLK returns 0 instead of 0x0A5C -> caught by adc_code assertion.
        CameoExecutionReport openClk = Ok(CameoJtagEngine.PreflightSimulated(
            source, "adc12s101_and_chips.cameo", faults: Ok(BoardFault.ParseList("open:ADC_SCLK"))));
        Assert.False(openClk.AllAssertionsPassed);
        Assert.Equal("ADC:0", openClk.Values[0]);
    }

    /// <verifies id="JF-LANG-001"/>
    /// <verifies id="JF-LANG-002"/>
    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void User_can_add_custom_chip_driver_in_workspace_cameo_module_without_recompiling()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), "jtagforge-custom-chip-" + Guid.NewGuid().ToString("N"));
        string chipsDir = Path.Combine(tempWorkspace, "chips");
        Directory.CreateDirectory(chipsDir);
        try
        {
            // User drops a brand-new chip driver into their workspace with zero C# changes.
            File.WriteAllText(Path.Combine(chipsDir, "custom_strap.cameo"), """
                export record StrapChecker {
                    gpio: CameoGpioBus
                    drivePin: string
                    sensePin: string

                    fn test_loopback() -> Result<boolean, JtagErrorInfo> {
                        return match self.gpio.write_pin(self.drivePin, true) {
                            Err(e) => Result.err(e),
                            Ok(_) => match self.gpio.read_pin(self.sensePin) {
                                Err(e) => Result.err(e),
                                Ok(hi) => match self.gpio.write_pin(self.drivePin, false) {
                                    Err(e) => Result.err(e),
                                    Ok(_) => match self.gpio.read_pin(self.sensePin) {
                                        Err(e) => Result.err(e),
                                        Ok(lo) => Result.ok(hi && !lo)
                                    }
                                }
                            }
                        }
                    }
                }

                export fn create_strap(gpio: CameoGpioBus, drivePin: string, sensePin: string) -> StrapChecker {
                    return StrapChecker { gpio = gpio, drivePin = drivePin, sensePin = sensePin }
                }
                """);

            const string testScript = """
                import { create_strap } from "chips/custom_strap"
                let gRes = jtag.gpio(0)
                return match gRes {
                    Ok(gpio) => {
                        let strap = create_strap(gpio, "LOOP_A", "LOOP_B")
                        let ok = strap.test_loopback()
                        let forbiddenBlocked = match gpio.write_pin("PWR_EN", true) {
                            Ok(_) => false,
                            Err(e) => e.code == "SAFETY_VIOLATION"
                        }
                        return ok.isOk() && ok.value(), forbiddenBlocked
                    },
                    Err(_) => {
                        return false, false
                    }
                }
                """;

            JtagHostContext host = JtagHostContext.CopperBenchSimulated(JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive) with
            {
                WorkspaceRoot = tempWorkspace,
            };
            var client = new JtagForgeClient(host);

            CameoExecutionReport report = Ok(client.RunCameoScript(testScript, "custom_test.cameo"));
            Assert.Equal(["true", "true"], report.Values);
        }
        finally
        {
            if (Directory.Exists(tempWorkspace))
                Directory.Delete(tempWorkspace, recursive: true);
        }
    }
}
