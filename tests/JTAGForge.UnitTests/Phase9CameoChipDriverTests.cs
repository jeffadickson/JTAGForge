using System.Reflection;
using Cameo;
using Cameo.Runtime.Interop;
using JTAGForge.Buses;
using JTAGForge.CameoJtag;
using JTAGForge.Commands;
using JTAGForge.Sdk;
using JTAGForge.Simulation;
using RailwayForge;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// The Cameo drivers in <c>chips/</c> and script access to board-file chips. Simulated or scripted evidence, not bench results.
/// </summary>
public class Phase9CameoChipDriverTests
{
    private const JtagCapabilities Drive = JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive;
    private const JtagCapabilities Write = Drive | JtagCapabilities.FlashWrite;

    /// <summary>Stops the script with the driver's own message when a step fails.</summary>
    private const string Prelude = """
        fn must<T>(result: Result<T, JtagErrorInfo>) -> T {
            if result.isErr() { error(result.issue().code .. ": " .. result.issue().message) }
            return result.value()
        }
        fn refused<T>(result: Result<T, JtagErrorInfo>) -> string {
            if result.isErr() { return result.issue().code }
            return "ALLOWED"
        }

        """;

    private static (JtagForgeClient Client, List<VirtualPcbBoard> Boards) Bench(JtagCapabilities granted)
    {
        var boards = new List<VirtualPcbBoard>();
        JtagHostContext host = JtagHostContext.CopperBenchSimulated(granted) with
        {
            CopperBenchFactory = faults => VirtualPcbBoard.CreateCopperBench(faults).Map(b => { boards.Add(b); return b; }),
        };
        return (new JtagForgeClient(host), boards);
    }

    /// <summary>Imports are placed first, as Cameo requires.</summary>
    private static string Script(string imports, string body) => imports + "\n" + Prelude + body;

    private static CameoExecutionReport RunOnBench(string imports, string body, JtagCapabilities granted = Write, string? fault = null)
    {
        CameoExecutionReport report = Ok(Bench(granted).Client.RunCameoScript(Script(imports, body), "driver.cameo", fault));
        Assert.True(report.AllAssertionsPassed, string.Join("; ", report.Assertions.Where(a => !a.Passed).Select(a => $"{a.Name} (line {a.Line}): {a.Detail}")));
        return report;
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void Spi_nor_driver_covers_every_function()
    {
        RunOnBench("import { create_spi_nor } from \"chips/spi_nor_flash\"", """
            let f = create_spi_nor(jtag.chip_spi("spiNor").value())
            jtag.assert_eq("id", 0x40, must(f.read_id())[1])
            jtag.assert_true("copper", must(f.verify_copper(0xEF, 0x40, 0x16)).sfdpValid)
            jtag.assert_eq("uid", 8, must(f.read_unique_id())[7])
            jtag.assert_eq("sfdp", 0x53, must(f.read_sfdp(0, 4))[0])
            must(f.program_and_verify(0x1000, { 1, 2, 3 }, true))
            must(f.program_and_verify(0x2000, { 4 }, false))
            must(f.erase_sector(0x1000))
            jtag.assert_eq("erased", 0xFF, must(f.read_bytes(0x1000, 1))[0])
            jtag.assert_eq("neighbour kept", 4, must(f.read_bytes(0x2000, 1))[0])
            must(f.erase_half_block(0x0))
            jtag.assert_eq("half block erased", 0xFF, must(f.read_bytes(0x2000, 1))[0])
            must(f.program_and_verify(0x0, { 5 }, false))
            must(f.erase_block(0x0))
            must(f.program_and_verify(0x0, { 6 }, false))
            must(f.erase_chip())
            must(f.write_status(2, 0x02))
            jtag.assert_eq("status 2", 0x02, must(f.read_status(2)))
            must(f.write_status(3, 0x60))
            jtag.assert_eq("status 3", 0x60, must(f.read_status(3)))

            // A protected flash ignores the erase, which the driver must notice.
            must(f.program_and_verify(0x0, { 7 }, false))
            must(f.write_status(1, 0x1C))
            jtag.assert_true("protected", refused(f.erase_sector(0x0)) == "DEVICE_MISMATCH")
            must(f.write_status(1, 0x00))
            must(f.erase_sector(0x0))

            must(f.power_down())
            jtag.assert_true("asleep", must(f.read_id())[0] != 0xEF)
            must(f.wake())
            jtag.assert_eq("awake", 0xEF, must(f.read_id())[0])
            jtag.assert_true("bad address", refused(f.erase_sector(0x10)) == "VALIDATION")
            jtag.assert_true("bad register", refused(f.read_status(4)) == "VALIDATION")
            """);
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void Spi_nand_driver_respects_protection_and_bad_blocks()
    {
        RunOnBench("import { create_spi_nand } from \"chips/spi_nand_flash\"", """
            let n = create_spi_nand(jtag.chip_spi("spiNand").value())
            must(n.reset())
            jtag.assert_eq("id", 0xAA, must(n.read_id())[1])
            must(n.verify_copper(0xEF, 0xAA))
            must(n.write_feature(0xA0, 0x7C))
            jtag.assert_true("protected", refused(n.erase_block(2, false)) == "VALIDATION")
            must(n.unlock())
            must(n.erase_block(2, false))
            must(n.program_page(130, 10, { 1, 2, 3 }, false))
            jtag.assert_bytes_eq("data", { 1, 2, 3 }, must(n.read_page(130, 10, 3)))
            jtag.assert_eq("ecc", 0, must(n.ecc_status()))
            must(n.erase_block(2, false))
            jtag.assert_eq("erased", 0xFF, must(n.read_page(130, 10, 1))[0])
            jtag.assert_true("good", !must(n.is_bad_block(2)))
            jtag.assert_true("bad", must(n.is_bad_block(1023)))
            jtag.assert_true("bad erase refused", refused(n.erase_block(1023, false)) == "DEVICE_MISMATCH")
            jtag.assert_true("bad program refused", refused(n.program_page(65472, 0, { 1 }, false)) == "DEVICE_MISMATCH")
            jtag.assert_true("chip reports failure", refused(n.erase_block(1023, true)) == "DEVICE_MISMATCH")
            jtag.assert_true("range", refused(n.read_page(0, 2300, 10)) == "VALIDATION")
            """);
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void Onfi_nand_driver_programs_erases_and_finds_bad_blocks()
    {
        RunOnBench("import { create_onfi_nand } from \"chips/onfi_nand\"", """
            let n = create_onfi_nand(jtag.chip_nand8().value())
            must(n.verify_copper(0x2C, 0xF1))
            let g = must(n.geometry())
            jtag.assert_eq("page", 2048, g.pageBytes)
            jtag.assert_eq("blocks", 1024, g.totalBlocks)
            jtag.assert_eq("id", 0xF1, must(n.read_id())[1])
            jtag.assert_eq("unique id", 11, must(n.read_unique_id())[1])
            must(n.set_feature(0x01, { 5, 0, 0, 0 }))
            jtag.assert_bytes_eq("feature", { 5, 0, 0, 0 }, must(n.get_feature(0x01)))
            let done = must(n.program(64, 2046, { 1, 2, 3, 4 }, true))
            jtag.assert_eq("spans pages", 2, done.pagesProgrammed)
            jtag.assert_bytes_eq("read", { 1, 2, 3, 4 }, must(n.read(64, 2046, 4)))
            must(n.program_with_spare(66, 2050, { 9 }, false))
            jtag.assert_eq("spare", 9, must(n.read_with_spare(66, 2050, 1))[0])
            jtag.assert_eq("erased", 1, must(n.erase_blocks(1, 1)))
            jtag.assert_eq("blank", 0xFF, must(n.read(64, 2046, 1))[0])
            jtag.assert_true("good", !must(n.is_bad_block(1)))
            jtag.assert_bytes_eq("bad blocks", { 1023 }, must(n.find_bad_blocks(1021, 3)))
            jtag.assert_true("bad block refused", refused(n.erase_blocks(1023, 1)) != "ALLOWED")
            jtag.assert_true("feature size", refused(n.set_feature(1, { 1 })) == "VALIDATION")
            """);
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void Ram_drivers_on_the_bench_cover_every_function()
    {
        RunOnBench("""
            import { create_spi_sram } from "chips/spi_sram"
            import { create_spi_fram } from "chips/spi_fram"
            import { create_i2c_eeprom } from "chips/i2c_memory"
            import { create_parallel_sram } from "chips/parallel_memory"
            """, """
            let sram = must(create_spi_sram(jtag.chip_spi("sram").value(), 131072))
            jtag.assert_true("sram check", must(sram.check()).outcome == "Pass")
            must(sram.set_mode("page"))
            jtag.assert_eq("sram page mode", 0x80, must(sram.read_mode()))
            jtag.assert_eq("sram write", 4, must(sram.write(30, { 1, 2, 3, 4 })))
            must(sram.set_mode("sequential"))
            jtag.assert_bytes_eq("sram read", { 1, 2, 3, 4 }, must(sram.read(30, 4)))
            jtag.assert_true("sram test", must(sram.test(0, 16)).originalRestored)
            jtag.assert_true("sram mode name", refused(sram.set_mode("fast")) == "VALIDATION")

            let fram = must(create_spi_fram(jtag.chip_spi("fram").value(), 8192))
            jtag.assert_true("fram check", must(fram.check()).outcome == "Pass")
            must(fram.write(100, { 7, 8 }))
            must(fram.set_block_protect(3))
            jtag.assert_eq("fram status", 0x0C, must(fram.read_status()))
            jtag.assert_true("fram protected", refused(fram.write(100, { 1, 1 })) == "DEVICE_MISMATCH")
            must(fram.set_block_protect(0))
            jtag.assert_bytes_eq("fram kept", { 7, 8 }, must(fram.read(100, 2)))
            must(fram.test(100, 8))
            must(fram.read_id())
            must(fram.sleep())
            must(fram.wake())
            jtag.assert_true("fram level", refused(fram.set_block_protect(4)) == "VALIDATION")

            let rom = must(create_i2c_eeprom(jtag.chip_i2c("eeprom").value(), 0x50, 256, 8))
            jtag.assert_true("eeprom present", must(rom.present()))
            must(rom.check())
            must(rom.write(6, { 1, 2, 3 }))
            jtag.assert_bytes_eq("eeprom read", { 1, 2, 3 }, must(rom.read(6, 3)))
            must(rom.test(0, 16))

            let ram = must(create_parallel_sram(jtag.chip_parallel("parallel").value()))
            jtag.assert_eq("parallel size", 256, ram.size_bytes())
            jtag.assert_true("parallel check", must(ram.check()).outcome == "Pass")
            jtag.assert_eq("parallel faults", 0, #must(ram.find_line_faults()))
            must(ram.write(3, { 5 }))
            jtag.assert_eq("parallel read", 5, must(ram.read(3, 1))[0])
            jtag.assert_eq("parallel lines", 8, must(ram.test(0, 8)).addressLinesProven)
            """);
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void At24_driver_splits_pages_and_waits_for_each_write()
    {
        var chip = new FakeI2cChip(1, busyPolls: 3, page: 8);
        RunWithFakes(chip, """
            import { create_at24 } from "chips/at24_eeprom"
            """, """
            let rom = create_at24(fakes.i2c(), 0x50)
            must(rom.write_and_verify(5, { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }))
            jtag.assert_true("range", refused(rom.write_and_verify(250, { 1, 2, 3, 4, 5, 6, 7 })) == "VALIDATION")
            """);
        Assert.Equal([.. Enumerable.Range(1, 12).Select(i => (byte)i)], chip.Memory[5..17]);
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void Drivers_for_chips_not_on_the_bench_send_the_right_commands()
    {
        var mram = new FakeSpiChip(3);
        RunWithFakes(mram, "import { create_spi_mram } from \"chips/spi_mram\"", """
            let m = must(create_spi_mram(fakes.spi(), 131072))
            jtag.assert_true("check", must(m.check()).outcome == "Pass")
            must(m.write(70000, { 1, 2 }))
            jtag.assert_bytes_eq("read", { 1, 2 }, must(m.read(70000, 2)))
            must(m.test(0, 8))
            must(m.set_block_protect(2))
            jtag.assert_eq("status", 0x08, must(m.read_status()))
            must(m.sleep())
            must(m.wake())
            """);
        Assert.Contains("B9", mram.Log);
        Assert.Contains("AB", mram.Log);
        Assert.Contains("02011170" + "0102", mram.Log);

        var eeprom = new FakeSpiChip(2) { BusyPolls = 2, Page = 64 };
        RunWithFakes(eeprom, "import { create_spi_eeprom } from \"chips/spi_eeprom\"", """
            let e = must(create_spi_eeprom(fakes.spi(), 32768, 64))
            jtag.assert_true("check", must(e.check()).outcome == "Pass")
            must(e.write(62, { 1, 2, 3, 4 }))
            jtag.assert_bytes_eq("read", { 1, 2, 3, 4 }, must(e.read(62, 4)))
            must(e.test(0, 8))
            must(e.set_block_protect(1))
            jtag.assert_true("page", refused(create_spi_eeprom(fakes.spi(), 32768, 48)) == "VALIDATION")
            """);
        Assert.Contains("02003E0102", eeprom.Log);
        Assert.Contains("0200400304", eeprom.Log);

        var psram = new FakeSpiChip(3) { Id = [0x0D, 0x5D, 1, 2, 3, 4, 5, 6] };
        RunWithFakes(psram, "import { create_spi_psram } from \"chips/spi_psram\"", """
            let p = must(create_spi_psram(fakes.spi()))
            jtag.assert_true("check", must(p.check()).outcome == "Pass")
            jtag.assert_eq("id", 6, must(p.read_id())[7])
            must(p.reset())
            """);
        Assert.Equal(["66", "99"], psram.Log[^2..]);

        var fram = new FakeI2cChip(2, busyPolls: 0, page: 0);
        RunWithFakes(fram, "import { create_i2c_fram, create_i2c_sram } from \"chips/i2c_memory\"", """
            let f = must(create_i2c_fram(fakes.i2c(), 0x50, 32768))
            must(f.write(0x1234, { 1, 2 }))
            jtag.assert_bytes_eq("read", { 1, 2 }, must(f.read(0x1234, 2)))
            must(must(create_i2c_sram(fakes.i2c(), 0x50, 2048)).test(0, 4))
            """);
        Assert.Equal([1, 2], fram.Memory[0x1234..0x1236]);
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void Dac_drivers_encode_outputs_and_only_move_them_when_asked()
    {
        var spi = new FakeSpiChip(3);
        RunWithFakes(spi, "import { create_mcp4921 } from \"chips/mcp4921\"", """
            let d = create_mcp4921(fakes.spi(), 2.5)
            must(d.set_code(0xABC, false))
            must(d.set_code(0xABC, true))
            must(d.set_volts(1.25))
            must(d.shut_down())
            jtag.assert_true("range", refused(d.set_code(4096, false)) == "VALIDATION")
            jtag.assert_true("volts", refused(d.set_volts(2.5)) == "VALIDATION")
            """);
        Assert.Equal(["3ABC", "1ABC", "3800", "2000"], spi.Log);

        var i2c = new FakeMcp4725();
        RunWithFakes(i2c, "import { create_mcp4725 } from \"chips/mcp4725\"", """
            let d = create_mcp4725(fakes.i2c(), 0x60, 3.3)
            jtag.assert_true("present", must(d.present()))
            jtag.assert_eq("power-up code", 0x800, must(d.read_state()).savedCode)
            """);
        Assert.Empty(i2c.Writes); // Looking at the DAC does not write to it.
        RunWithFakes(i2c, "import { create_mcp4725 } from \"chips/mcp4725\"", """
            let d = create_mcp4725(fakes.i2c(), 0x60, 3.3)
            must(d.set_code(0x123))
            jtag.assert_eq("code", 0x123, must(d.read_state()).code)
            must(d.set_volts(1.65))
            must(d.power_down(1))
            must(d.save(0xABC))
            jtag.assert_eq("saved", 0xABC, must(d.read_state()).savedCode)
            jtag.assert_true("range", refused(d.set_code(-1)) == "VALIDATION")
            """);
        Assert.Equal(["0123", "0800", "1000", "60ABC0"], i2c.Writes);
    }

    /// <verifies id="JF-LANG-003"/>
    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public void Drivers_cannot_change_stored_data_without_flash_write()
    {
        CameoExecutionReport report = RunOnBench("""
            import { create_spi_nor } from "chips/spi_nor_flash"
            import { create_spi_nand } from "chips/spi_nand_flash"
            import { create_onfi_nand } from "chips/onfi_nand"
            import { create_spi_fram } from "chips/spi_fram"
            import { create_parallel_sram } from "chips/parallel_memory"
            """, """
            let nor = create_spi_nor(jtag.chip_spi("spiNor").value())
            let nand = create_spi_nand(jtag.chip_spi("spiNand").value())
            let onfi = create_onfi_nand(jtag.chip_nand8().value())
            let fram = must(create_spi_fram(jtag.chip_spi("fram").value(), 8192))
            let bus = jtag.chip_parallel("parallel").value()
            let ram = must(create_parallel_sram(bus))
            must(fram.check())
            must(ram.read(0, 4))
            let codes = [
                refused(nor.erase_chip()), refused(nor.erase_sector(0)), refused(nor.write_status(1, 0)), refused(nor.program_and_verify(0, { 1 }, false)),
                refused(nand.unlock()), refused(nand.erase_block(0, true)), refused(nand.program_page(0, 0, { 1 }, true)),
                refused(onfi.erase_blocks(0, 1)), refused(onfi.program(0, 0, { 1 }, false)), refused(onfi.set_feature(1, { 0, 0, 0, 0 })),
                refused(fram.write(0, { 1 })), refused(fram.test(0, 8)), refused(fram.set_block_protect(0)),
                refused(ram.write(0, { 1 })), refused(ram.test(0, 8)), refused(bus.write_words({ 0 }, { 1 }))
            ]
            for code in codes { jtag.assert_true("denied", code == "UNAUTHORIZED", code) }
            """, Drive);
        Assert.Equal(16, report.Assertions.Count);
    }

    /// <verifies id="JF-LANG-003"/>
    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Scripts_keep_other_chips_deselected_even_when_they_name_raw_pins()
    {
        (JtagForgeClient client, List<VirtualPcbBoard> boards) = Bench(Write);
        CameoExecutionReport report = Ok(client.RunCameoScript("""
            let nor = jtag.spi("CS_N", "SCK", "MOSI", "MISO").value()
            let ok = nor.transfer({ 0x9F }, 3).value()[0] == 0xEF
            let gpio = jtag.gpio().value()
            gpio.write_pin("SCK", true)
            gpio.write_pin("SCK", false)
            let held = gpio.read_pin("DAC_CS_N").value()
            return ok, held, jtag.check_chips().value().failed
            """));
        Assert.Equal(["true", "true", "0"], report.Values);
        Assert.Equal(0, boards[^1].DacClocksWhileSelected);

        // Naming the DAC's own select is the only way to reach it.
        Ok(client.RunCameoScript("jtag.spi(\"DAC_CS_N\", \"SCK\", \"MOSI\", \"MISO\").value().transfer({ 0x30, 0 })"));
        Assert.Equal(16, boards[^1].DacClocksWhileSelected);
        Assert.Contains("is not an SPI chip", Ok(client.RunCameoScript("return jtag.chip_spi(\"dac\").issue().message")).Values[0]);

        // A script that forbids a select cannot use the bus, because that chip could no longer be kept quiet.
        Assert.Equal(["SAFETY_VIOLATION"], Ok(client.RunCameoScript("""
            jtag.forbid_pin("DAC_CS_N")
            return jtag.chip_spi("spiNor").issue().code
            """)).Values);
    }

    /// <verifies id="JF-LANG-003"/>
    [Fact]
    public void Board_check_example_reports_the_faulty_chip()
    {
        string source = File.ReadAllText(FixturePath("board_check.cameo"));
        JtagForgeClient client = Bench(Drive).Client;
        CameoExecutionReport healthy = Ok(client.RunCameoScript(source, "board_check.cameo"));
        Assert.True(healthy.AllAssertionsPassed);
        Assert.Equal(["passed=9 failed=0 inconclusive=0 notTested=1"], healthy.Values);

        CameoExecutionReport faulty = Ok(client.RunCameoScript(source, "board_check.cameo", "open:FRAM_CS_N"));
        Assert.Equal("fram", Assert.Single(faulty.Assertions, a => !a.Passed).Name);

        // Preflight on the virtual board sees the same chips.
        Assert.True(Ok(client.PreflightSimulated(source, "board_check.cameo")).AllAssertionsPassed);
        Assert.True(Ok(Bench(Write).Client.RunCameoScript(File.ReadAllText(FixturePath("chip_drivers.cameo")), "chip_drivers.cameo")).AllAssertionsPassed);
    }

    /// <verifies id="JF-LANG-003"/>
    /// <verifies id="JF-SAFE-001"/>
    [Fact]
    public void Scripts_reach_board_file_chips_on_a_hardware_probe_only_when_the_chain_matches()
    {
        using var bench = new Phase7RealBoardAndOnfiProgrammingTests.Bench();
        string json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "boards", "copper-bench-example.json"));
        string source = File.ReadAllText(FixturePath("board_check.cameo"));

        CameoExecutionReport report = Ok(new JtagForgeClient(Ok(bench.Host(Drive))).RunCameoScript(source));
        Assert.Equal(["passed=9 failed=0 inconclusive=0 notTested=1"], report.Values);
        Assert.False(report.IsSimulated);

        var wrong = new JtagForgeClient(Ok(bench.Host(Drive, json.Replace("0x0000081B", "0x0000181B"))));
        CameoExecutionReport refused = Ok(wrong.RunCameoScript("return jtag.spi(\"CS_N\", \"SCK\", \"MOSI\", \"MISO\").issue().message"));
        Assert.Contains("no pin was driven", refused.Values[0]);

        var bare = new JtagForgeClient(Ok(bench.Host(Drive, """{"name":"bare"}""")));
        Assert.Contains("--board-file", Ok(bare.RunCameoScript("return jtag.check_chips().issue().message")).Values[0]);
    }

    /// <verifies id="JF-LANG-001"/>
    [Fact]
    public void Type_prelude_lists_every_function_scripts_can_call()
    {
        string prelude = CameoJtagEngine.GetTypePrelude();
        foreach (Type type in new[] { typeof(JtagHostModule), typeof(CameoSpiBus), typeof(CameoNand8Bus), typeof(CameoI2cBus), typeof(CameoGpioBus), typeof(CameoParallelBus), typeof(CameoChipMemory) })
        {
            string name = type == typeof(JtagHostModule) ? "JtagHost" : type.Name;
            string record = prelude[prelude.IndexOf($"global record {name}\n".ReplaceLineEndings(prelude.Contains("\r\n") ? "\r\n" : "\n"), StringComparison.Ordinal)..];
            record = record[..record.IndexOf("\nend", StringComparison.Ordinal)];
            foreach (CustomAttributeData exposed in type.GetMethods().SelectMany(m => m.CustomAttributes).Where(a => a.AttributeType == typeof(ExposeAttribute)))
                Assert.Contains($"    {exposed.ConstructorArguments[0].Value}: function(", record);
        }
    }

    private static void RunWithFakes(object chip, string imports, string body)
    {
        using CameoEngine engine = CameoEngine.CreateHermetic(2_000_000, [AppContext.BaseDirectory]);
        var host = new JtagHostModule(new PinSafetyPolicy([]), Write, null, null, null, null, "fakes", true, null, null, CancellationToken.None);
        engine.Expose("jtag", host);
        engine.Expose("fakes", new FakeBuses(chip));
        engine.RunString(Script(imports, body), "fake.cameo");
        Assert.NotEmpty(host.Assertions);
        Assert.True(host.Assertions.All(a => a.Passed), string.Join("; ", host.Assertions.Where(a => !a.Passed).Select(a => $"{a.Name}: {a.Detail}")));
    }

    public sealed class FakeBuses(object chip)
    {
        [Expose("spi")]
        public CameoSpiBus Spi() => new((ISpiBus)chip, Write, CancellationToken.None);

        [Expose("i2c")]
        public CameoI2cBus I2c() => new((II2cBus)chip, Write, CancellationToken.None);
    }

    private static ValueTask<Result<T, JtagError>> Done<T>(T value) => ValueTask.FromResult(new Result<T, JtagError>(value));

    /// <summary>An SPI memory with a write-enable latch, block-protect bits and, for an EEPROM, pages and a busy time.</summary>
    private sealed class FakeSpiChip(int addressBytes) : ISpiBus
    {
        private readonly byte[] memory = new byte[1 << 17];
        private byte status;
        private int busy;

        public List<string> Log { get; } = [];

        public byte[] Id { get; init; } = [];

        public int BusyPolls { get; init; }

        public int Page { get; init; }

        public ValueTask<Result<bool, JtagError>> SampleMisoIdleAsync(CancellationToken cancellationToken) => Done(true);

        public ValueTask<Result<byte[], JtagError>> TransferAsync(ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
        {
            byte[] t = tx.ToArray();
            byte[] rx = Enumerable.Repeat((byte)0xFF, rxLength).ToArray();
            if (rxLength == 0)
                Log.Add(Convert.ToHexString(t));
            if (busy > 0 && t[0] != 0x05)
                return Done(rx); // A busy part ignores everything but a status read.

            int at = t[0] is 0x02 or 0x03 && t.Length > addressBytes ? t[1..(1 + addressBytes)].Aggregate(0, (a, b) => (a << 8) | b) : 0;
            switch (t[0])
            {
                case 0x05:
                    Array.Fill(rx, (byte)(status | (busy > 0 ? 1 : 0)));
                    busy = Math.Max(0, busy - 1);
                    break;
                case 0x06:
                    status |= 0x02;
                    break;
                case 0x04:
                    status &= 0xFD;
                    break;
                case 0x9F when Id.Length > 0:
                    Id.AsSpan(0, Math.Min(rxLength, Id.Length)).CopyTo(rx);
                    break;
                case 0x01 when (status & 0x02) != 0:
                    status = (byte)(t[1] & 0x0C);
                    busy = BusyPolls;
                    break;
                case 0x03:
                    memory.AsSpan(at, rxLength).CopyTo(rx);
                    break;
                case 0x02 when (status & 0x02) != 0:
                    byte[] data = t[(1 + addressBytes)..];
                    for (int i = 0; i < data.Length; i++)
                        memory[Page == 0 ? at + i : (at & -Page) | ((at + i) & (Page - 1))] = data[i];
                    status &= 0xFD;
                    busy = BusyPolls;
                    break;
            }

            return Done(rx);
        }
    }

    /// <summary>An I2C memory; an EEPROM wraps inside its page and does not acknowledge while busy.</summary>
    private sealed class FakeI2cChip(int addressBytes, int busyPolls, int page) : II2cBus
    {
        private int busy;

        public byte[] Memory { get; } = new byte[0x1_0000];

        public ValueTask<Result<I2cIdleState, JtagError>> SampleBusIdleAsync(CancellationToken cancellationToken) => Done(new I2cIdleState(true, true));

        public ValueTask<Result<bool, JtagError>> ProbeAddressAsync(byte address7, CancellationToken cancellationToken) => Done(--busy < 0);

        public ValueTask<Result<byte[], JtagError>> WriteReadAsync(byte address7, ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
        {
            if (busy > 0)
                return ValueTask.FromResult(new Result<byte[], JtagError>(new JtagError.DeviceMismatch("ACK", "NACK", "No acknowledge.")));
            byte[] t = tx.ToArray();
            int at = addressBytes == 1 ? t[0] : (t[0] << 8) | t[1];
            byte[] data = t[addressBytes..];
            for (int i = 0; i < data.Length; i++)
                Memory[page == 0 ? at + i : (at & -page) | ((at + i) & (page - 1))] = data[i];
            if (data.Length > 0)
                busy = busyPolls;
            return Done(Memory.AsSpan(at, rxLength).ToArray());
        }
    }

    private sealed class FakeMcp4725 : II2cBus
    {
        private int code = 0x800;
        private int saved = 0x800;
        private int mode;
        private int busy;

        public List<string> Writes { get; } = [];

        public ValueTask<Result<I2cIdleState, JtagError>> SampleBusIdleAsync(CancellationToken cancellationToken) => Done(new I2cIdleState(true, true));

        public ValueTask<Result<bool, JtagError>> ProbeAddressAsync(byte address7, CancellationToken cancellationToken) => Done(address7 == 0x60);

        public ValueTask<Result<byte[], JtagError>> WriteReadAsync(byte address7, ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
        {
            byte[] t = tx.ToArray();
            if (t.Length > 0)
                Writes.Add(Convert.ToHexString(t));
            if (t.Length == 2)
                (mode, code) = ((t[0] >> 4) & 3, ((t[0] & 0x0F) << 8) | t[1]);
            if (t.Length == 3)
                (mode, code, saved, busy) = (0, (t[1] << 4) | (t[2] >> 4), (t[1] << 4) | (t[2] >> 4), 2);
            byte[] state = [(byte)((busy-- > 0 ? 0x40 : 0xC0) | (mode << 1)), (byte)(code >> 4), (byte)(code << 4), (byte)(saved >> 8), (byte)saved];
            return Done(state[..rxLength]);
        }
    }
}
