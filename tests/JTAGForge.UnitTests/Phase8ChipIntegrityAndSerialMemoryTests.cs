using System.Text.Json.Nodes;
using JTAGForge.Buses;
using JTAGForge.Commands;
using JTAGForge.Devices;
using JTAGForge.Sdk;
using JTAGForge.Simulation;
using RailwayForge;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// Read-only copper checks across every described chip, and serial RAM read/write/test. Simulated evidence, not bench results.
/// </summary>
public class Phase8ChipIntegrityAndSerialMemoryTests
{
    private const JtagCapabilities Drive = JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive;
    private const JtagCapabilities Write = Drive | JtagCapabilities.FlashWrite;
    private static readonly CancellationToken None = CancellationToken.None;

    private static string BoardJson => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "boards", "copper-bench-example.json"));

    /// <summary>A client on the virtual bench that also exposes the board each command ran against.</summary>
    private static (JtagForgeClient Client, List<VirtualPcbBoard> Boards) Bench(JtagCapabilities granted)
    {
        var boards = new List<VirtualPcbBoard>();
        JtagHostContext host = JtagHostContext.CopperBenchSimulated(granted) with
        {
            CopperBenchFactory = faults => VirtualPcbBoard.CreateCopperBench(faults).Map(b => { boards.Add(b); return b; }),
        };
        return (new JtagForgeClient(host), boards);
    }

    private static ChipCheckOutcome Outcome(CopperCheckReport report, string chip) => report.Chips.Single(c => c.Chip == chip).Outcome;

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task Check_all_passes_every_readable_chip_and_never_clocks_the_dac()
    {
        (JtagForgeClient client, List<VirtualPcbBoard> boards) = Bench(Drive);
        CopperCheckReport report = Ok(await client.CheckAllChipsAsync());

        Assert.All(report.Chips.Where(c => c.Chip != "dac"), c => Assert.True(c.Outcome == ChipCheckOutcome.Pass, $"{c.Chip}: {c.Detail}"));
        Assert.Equal((9, 0, 0, 1), (report.Passed, report.Failed, report.Inconclusive, report.NotTested));
        Assert.Equal(ChipCheckOutcome.NotTested, Outcome(report, "dac"));
        Assert.Equal(0, boards.Single().DacClocksWhileSelected);

        // The dedicated commands deselect other chips too.
        Ok(await client.VerifySpiNorAsync());
        Assert.Equal(0, boards[^1].DacClocksWhileSelected);

        // Without the hold the same traffic does reach the DAC, so the zeros above mean something.
        CopperRig unheld = CopperRig.Create();
        Ok(await unheld.NorBus().TransferAsync(new byte[] { 0x9F }, 3, None));
        Assert.True(unheld.Board.DacClocksWhileSelected > 0);
    }

    /// <verifies id="JF-DEV-005"/>
    [Theory]
    [InlineData("open:SRAM_CS_N", "sram")]
    [InlineData("stuck1:FRAM_CS_N", "fram")]
    [InlineData("open:FRAM_CS_N", "fram")]
    [InlineData("stuck1:ADC_SDATA", "adc")]
    public async Task A_fault_on_one_chip_is_reported_while_the_others_still_pass(string fault, string chip)
    {
        CopperCheckReport report = Ok(await Bench(Drive).Client.CheckAllChipsAsync(faultSpecs: fault));
        Assert.Equal(ChipCheckOutcome.Fail, Outcome(report, chip));
        Assert.Equal((8, 1), (report.Passed, report.Failed));
    }

    /// <verifies id="JF-DEV-005"/>
    [Theory]
    [InlineData("open:SCK")]
    [InlineData("stuck0:SCK")]
    [InlineData("open:MOSI")]
    [InlineData("stuck1:MOSI")]
    [InlineData("stuck0:MISO")]
    [InlineData("stuck1:MISO")]
    [InlineData("short:MOSI:SCK")]
    [InlineData("short:MOSI:MISO")]
    public async Task Shared_bus_faults_never_let_a_serial_memory_pass(string fault)
    {
        CopperCheckReport report = Ok(await Bench(Drive).Client.CheckAllChipsAsync(faultSpecs: fault));
        Assert.NotEqual(ChipCheckOutcome.Pass, Outcome(report, "sram"));
        Assert.Equal(ChipCheckOutcome.Fail, Outcome(report, "fram"));
        Assert.Equal(ChipCheckOutcome.Pass, Outcome(report, "adc"));
    }

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task A_stuck_line_that_matches_the_expected_value_is_inconclusive_not_a_pass()
    {
        CopperCheckReport report = Ok(await Bench(Drive).Client.CheckAllChipsAsync("adc", "stuck0:ADC_SDATA"));
        ChipIntegrityResult adc = Assert.Single(report.Chips);
        Assert.Equal(ChipCheckOutcome.Inconclusive, adc.Outcome);
        Assert.Contains("never changed level", adc.Detail);
    }

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task Checks_send_only_reads_and_leave_writing_disabled()
    {
        var fram = new ScriptedBus(tx => tx[0] == 0x05 ? [0x00] : []);
        var chip = new ChipSpec("f", ChipKind.SpiFram, SizeBytes: 8192);

        // The latch never reads as set, yet the chip must still be told to disable writing.
        Assert.Equal(ChipCheckOutcome.Fail, Ok(await ChipIntegrityVerifier.VerifySpiAsync(fram, chip, None)).Outcome);
        Assert.Equal(["05", "06", "05", "04", "05"], fram.Sent);

        fram.Sent.Clear();
        Assert.Contains("Nothing was written", Err(await new SpiMemory(fram, chip).WriteAndVerifyAsync(0, new byte[] { 1 }, None)).Message);
        Assert.DoesNotContain(fram.Sent, s => s.StartsWith("02", StringComparison.Ordinal));
    }

    /// <verifies id="JF-DEV-005"/>
    [Theory]
    [InlineData("0D5D", null, ChipCheckOutcome.Pass)]
    [InlineData("0D55", null, ChipCheckOutcome.Inconclusive)]
    [InlineData("0D5D", "9D", ChipCheckOutcome.Fail)]
    [InlineData("FFFF", null, ChipCheckOutcome.Fail)]
    [InlineData("0000", null, ChipCheckOutcome.Fail)]
    public async Task Psram_is_checked_by_id_and_refuses_data_access(string id, string? expected, ChipCheckOutcome outcome)
    {
        var bus = new ScriptedBus(_ => Convert.FromHexString(id));
        var chip = new ChipSpec("p", ChipKind.SpiPsram, expected is null ? null : Convert.FromHexString(expected), 8 << 20);
        Assert.Equal(outcome, Ok(await ChipIntegrityVerifier.VerifySpiAsync(bus, chip, None)).Outcome);
        Assert.Equal(["9F000000"], bus.Sent);
        Assert.Contains("PSRAM", Err(await new SpiMemory(bus, chip).ReadAsync(0, 1, None)).Message);
    }

    /// <verifies id="JF-DEV-005"/>
    [Theory]
    [InlineData("sram", 0x40)]
    [InlineData("sram", 0x80)]
    [InlineData("sram", 0x00)]
    [InlineData("fram", 0x40)]
    public async Task Serial_memory_writes_reads_and_tests_in_every_sram_mode(string name, int mode)
    {
        CopperRig rig = CopperRig.Create();
        (SpiPinMap pins, ChipSpec chip) = name == "sram"
            ? (rig.Board.SramPins, new ChipSpec("sram", ChipKind.SpiSram, SizeBytes: VirtualPcbBoard.SramBytes))
            : (rig.Board.FramPins, new ChipSpec("fram", ChipKind.SpiFram, SizeBytes: VirtualPcbBoard.FramBytes));
        BsdlSpiBus bus = Ok(BsdlSpiBus.Create(rig.Session, rig.Board.Chain, 0, pins, rig.Board.SafetyPolicy));
        if (name == "sram")
            Ok(await bus.TransferAsync(new byte[] { 0x01, (byte)mode }, 0, None));

        uint address = (uint)chip.SizeBytes - 80; // Crosses 32-byte pages and, on the SRAM, needs the 17th address bit.
        byte[] before = Ok(await new SpiMemory(bus, chip).ReadAsync(address, 80, None));
        Assert.True(Ok(await new SpiMemory(bus, chip).TestAsync(address + 3, 50, None)).OriginalRestored);
        Assert.Equal(before, Ok(await new SpiMemory(bus, chip).ReadAsync(address, 80, None)));

        byte[] data = [.. Enumerable.Range(1, 70).Select(i => (byte)(i * 3))];
        Assert.True(Ok(await new SpiMemory(bus, chip).WriteAndVerifyAsync(address + 5, data, None)).Verified);
        byte[] after = [.. before];
        data.CopyTo(after, 5);
        Assert.Equal(after, Ok(await new SpiMemory(bus, chip).ReadAsync(address, 80, None)));
        Assert.IsType<JtagError.Validation>(Err(await new SpiMemory(bus, chip).ReadAsync(address, 81, None)));
    }

    /// <verifies id="JF-DEV-005"/>
    /// <verifies id="JF-RAIL-002"/>
    [Fact]
    public async Task Eeprom_writes_split_at_pages_and_report_what_was_lost_or_left_undone()
    {
        var eeprom = new FakeEeprom();
        var chip = new ChipSpec("e", ChipKind.SpiEeprom, SizeBytes: 256, PageBytes: 16);
        byte[] data = [.. Enumerable.Range(0, 40).Select(i => (byte)(i + 1))];
        Ok(await new SpiMemory(eeprom, chip).WriteAndVerifyAsync(10, data, None));
        Assert.Equal(["020A", "0210", "0220", "0230"], eeprom.Sent.Where(s => s.StartsWith("02", StringComparison.Ordinal)).Select(s => s[..4]));

        // A write-protected area: the test fails, but nothing was lost.
        eeprom.Protected = true;
        Assert.Contains("contents were restored", Assert.IsType<JtagError.DeviceMismatch>(Err(await new SpiMemory(eeprom, chip).TestAsync(10, 4, None))).Message);

        // Writing stops working after the first pattern: the original bytes must appear in the recovery report.
        eeprom.Protected = false;
        eeprom.WritesUntilProtected = 1;
        var unknown = Assert.IsType<JtagError.OutcomeUnknown>(Err(await new SpiMemory(eeprom, chip).TestAsync(10, 4, None)));
        Assert.Contains("01020304", unknown.Report.Guidance);

        eeprom.Protected = false;
        using var cts = new CancellationTokenSource();
        eeprom.OnWrite = cts.Cancel;
        Assert.Contains("6 of 40", Assert.IsType<JtagError.OutcomeUnknown>(Err(await new SpiMemory(eeprom, chip).WriteAndVerifyAsync(10, data, cts.Token))).Message);
    }

    /// <verifies id="JF-DEV-005"/>
    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public async Task Memory_commands_need_flash_write_and_a_known_chip()
    {
        JtagForgeClient driveOnly = Bench(Drive).Client;
        Assert.IsType<JtagError.Unauthorized>(Err(await driveOnly.WriteMemoryAsync("sram", 0, [1])));
        Assert.IsType<JtagError.Unauthorized>(Err(await driveOnly.TestMemoryAsync("sram")));
        Assert.Contains("sram, fram", Err(await driveOnly.ReadMemoryAsync("nope", 0, 1)).Message);
        Assert.Contains("eeprom", Err(await driveOnly.CheckAllChipsAsync("nope")).Message);
        Assert.IsType<JtagError.Unauthorized>(Err(await Bench(JtagCapabilities.ReadOnly).Client.CheckAllChipsAsync()));

        (JtagForgeClient writer, List<VirtualPcbBoard> boards) = Bench(Write);
        Assert.Equal(4, Ok(await writer.WriteMemoryAsync("sram", 0x1_0000, [1, 2, 3, 4])).BytesWritten);
        Assert.Equal(32, Ok(await writer.TestMemoryAsync("fram")).BytesTested);
        Assert.All(boards, b => Assert.Equal(0, b.DacClocksWhileSelected));
        Assert.IsType<JtagError.DeviceMismatch>(Err(await writer.TestMemoryAsync("fram", faultSpecs: "open:MOSI")));
    }

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task Example_board_file_checks_every_chip_on_a_hardware_probe()
    {
        using var bench = new Phase7RealBoardAndOnfiProgrammingTests.Bench();
        var registry = new JtagCommandRegistry(Ok(bench.Host(Write)));
        JsonNode report = JsonNode.Parse(Ok(await registry.InvokeAsync("copper.check_all", new Dictionary<string, string>())))!;
        Assert.Equal((9, 0, 0, 1), (report["passed"]!.GetValue<int>(), report["failed"]!.GetValue<int>(), report["inconclusive"]!.GetValue<int>(), report["notTested"]!.GetValue<int>()));
        Assert.Equal("Pass", report["chips"]![0]!["outcome"]!.GetValue<string>());

        var write = new Dictionary<string, string> { ["chip"] = "sram", ["address"] = "0x1FFF0", ["hexData"] = "DEADBEEF" };
        Ok(await registry.InvokeAsync("memory.write", write));
        JsonNode read = JsonNode.Parse(Ok(await registry.InvokeAsync("memory.read", new Dictionary<string, string> { ["chip"] = "sram", ["address"] = "0x1FFF0", ["length"] = "4" })))!;
        Assert.Equal("DEADBEEF", read["hexData"]!.GetValue<string>());
    }

    /// <verifies id="JF-DEV-005"/>
    /// <verifies id="JF-SAFE-002"/>
    [Theory]
    [InlineData("\"kind\": \"spiSram\"", "\"kind\": \"spiRam\"", "not one of")]
    [InlineData("\"kind\": \"spiSram\"", "\"kind\": \"3\"", "not one of")]
    [InlineData("\"name\": \"fram\"", "\"name\": \"sram\"", "its own name")]
    [InlineData("\"name\": \"fram\"", "\"name\": \"spiNor\"", "its own name")]
    [InlineData("\"sizeBytes\": 8192", "\"sizeBytes\": 512", "512-byte")]
    [InlineData("\"send\": \"00\"", "\"send\": \"4000\"", "one-byte register")]
    [InlineData("\"address\": \"0x50\"", "\"address\": \"0x90\"", "7-bit")]
    [InlineData("\"oe\": \"V2\"", "\"oe\": \"V1\"", "already used")]
    [InlineData("\"U8\", ", "", "not 256")]
    [InlineData("\"kind\": \"i2cEeprom\"", "\"kind\": \"i2cEeprom\", \"cs\": \"P1\"", "no chip select")]
    [InlineData("\"mask\": \"F000\"", "\"mask\": \"F0\"", "as long as")]
    [InlineData("\"cs\": \"T3\"", "\"cs\": \"M1\"", "forbidden")]
    [InlineData("\"hold\": { \"L15\": \"high\" }", "\"hold\": { \"T3\": \"low\" }", "cannot be held low")]
    [InlineData("\"hold\": { \"L15\": \"high\" }", "\"hold\": { \"DAC_CS_N\": \"low\" }", "cannot be held low")]
    public void Bad_chip_entries_are_rejected_at_startup(string from, string to, string expected)
    {
        using var bench = new Phase7RealBoardAndOnfiProgrammingTests.Bench();
        string json = BoardJson;
        Assert.Contains(from, json);
        Assert.Contains(expected, Assert.IsType<JtagError.Validation>(Err(bench.Host(Drive, json.Replace(from, to)))).Message);
    }

    /// <verifies id="JF-DEV-005"/>
    [Theory]
    [InlineData("open:MEM_CE_N", ChipCheckOutcome.Inconclusive)] // Nothing drives the bus, so it reads a constant.
    [InlineData("open:MEM_OE_N", ChipCheckOutcome.Inconclusive)]
    [InlineData("open:MEM_A(3)", ChipCheckOutcome.Inconclusive)]
    [InlineData("open:NAND_IO(5)", ChipCheckOutcome.Inconclusive)]
    [InlineData("stuck0:MEM_WE_N", ChipCheckOutcome.Fail)]
    [InlineData("stuck0:MEM_A(3)", ChipCheckOutcome.Fail)]
    [InlineData("stuck1:NAND_IO(5)", ChipCheckOutcome.Fail)]
    [InlineData("short:MEM_A(0):MEM_A(7)", ChipCheckOutcome.Fail)]
    [InlineData("short:MEM_A(2):NAND_IO(1)", ChipCheckOutcome.Fail)]
    public async Task Parallel_memory_faults_never_pass_and_the_write_test_catches_opens(string fault, ChipCheckOutcome outcome)
    {
        JtagForgeClient client = Bench(Write).Client;
        ChipIntegrityResult result = Assert.Single(Ok(await client.CheckAllChipsAsync("parallel", fault)).Chips);
        Assert.True(outcome == result.Outcome, $"{result.Outcome}: {result.Detail}");
        Assert.True((await client.TestMemoryAsync("parallel", 0x20, 8, fault)).IsError);
    }

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task Parallel_write_enable_open_passes_the_read_only_check_but_fails_the_memory_test()
    {
        JtagForgeClient client = Bench(Write).Client;
        ChipIntegrityResult result = Assert.Single(Ok(await client.CheckAllChipsAsync("parallel", "open:MEM_WE_N")).Chips);
        Assert.Equal(ChipCheckOutcome.Pass, result.Outcome);
        Assert.Contains("Write enable is not proven", result.Detail);
        Assert.Contains("contents were restored", Err(await client.TestMemoryAsync("parallel", 0, 16, "open:MEM_WE_N")).Message);
    }

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task Parallel_memory_reads_writes_and_restores()
    {
        CopperRig rig = CopperRig.Create();
        BsdlParallelBus bus = Ok(BsdlParallelBus.Create(rig.Session, rig.Board.Chain, 0, rig.Board.ParallelPins, rig.Board.SafetyPolicy));
        var memory = new ParallelMemory(bus, new ChipSpec("p", ChipKind.ParallelFram, SizeBytes: 256));
        byte[] before = Ok(await memory.ReadAsync(0, 256, None));
        Assert.Equal([.. Enumerable.Range(0, 256).Select(i => (byte)((i * 29) ^ 0x5A))], before);

        MemoryTestReport test = Ok(await memory.TestAsync(0x30, 16, None));
        Assert.Equal((8, 16 + 9), (test.AddressLinesProven, test.BytesTested));
        Assert.Equal(before, Ok(await memory.ReadAsync(0, 256, None)));

        Ok(await memory.WriteAndVerifyAsync(0xFC, new byte[] { 1, 2, 3, 4 }, None));
        Assert.Equal([.. before[..0xFC], 1, 2, 3, 4], Ok(await memory.ReadAsync(0, 256, None)));
    }

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task Sixteen_bit_memory_uses_byte_addresses_and_finds_an_open_address_line()
    {
        var chip = new ChipSpec("w", ChipKind.ParallelSram, SizeBytes: 2048);
        var bus = new FakeWideBus();
        var memory = new ParallelMemory(bus, chip);

        // Blank memory cannot prove the lines by reading, but may still be tested.
        Assert.Equal(ChipCheckOutcome.Inconclusive, Ok(await ChipIntegrityVerifier.VerifyParallelAsync(bus, chip, None)).Outcome);
        Ok(await memory.WriteAndVerifyAsync(6, new byte[] { 0x11, 0x22, 0x33, 0x44 }, None));
        Assert.Equal((0x2211u, 0x4433u), (bus.Memory[3], bus.Memory[4]));
        Assert.Equal(10, Ok(await memory.TestAsync(1024, 8, None)).AddressLinesProven);
        Assert.Equal((0x2211u, 0x4433u), (bus.Memory[3], bus.Memory[4]));
        Assert.Contains("multiples of 2", Err(await memory.ReadAsync(1, 2, None)).Message);

        bus.OpenAddressLine = 7;
        Assert.Contains("contents were restored", Err(await memory.TestAsync(0, 8, None)).Message);
        Assert.Equal((0x2211u, 0x4433u), (bus.Memory[3], bus.Memory[4]));
    }

    /// <verifies id="JF-DEV-005"/>
    [Theory]
    [InlineData(ChipKind.I2cEeprom, 256, 250, "50:FA", "50:00")]
    [InlineData(ChipKind.I2cFram, 2048, 0x2FE, "52:FE", "53:00")]   // High address bits travel in the device address.
    [InlineData(ChipKind.I2cEeprom, 32768, 0x12FE, "50:12FE", "50:1300")]
    [InlineData(ChipKind.I2cSram, 512, 0xFE, "50:00FE", "50:0100")]
    public async Task I2c_memories_address_writes_by_size_and_kind(ChipKind kind, int size, int address, string first, string second)
    {
        var bus = new FakeI2cMemory(kind == ChipKind.I2cSram ? size > 256 : size > 2048, kind == ChipKind.I2cEeprom);
        var memory = new I2cMemory(bus, 0x50, new ChipSpec("m", kind, SizeBytes: size));
        byte[] data = [1, 2, 3, 4, 5, 6];
        Ok(await memory.WriteAndVerifyAsync((uint)address, data, None));
        Assert.StartsWith(first, bus.Writes[0]);
        if (size > 256)
            Assert.StartsWith(second, bus.Writes[1]);
        Assert.True(Ok(await memory.TestAsync((uint)address, 6, None)).OriginalRestored);
        Assert.Equal(data, Ok(await memory.ReadAsync((uint)address, 6, None)));
    }

    /// <verifies id="JF-DEV-005"/>
    [Fact]
    public async Task I2c_eeprom_on_the_bench_can_be_tested()
    {
        (JtagForgeClient client, List<VirtualPcbBoard> boards) = Bench(Write);
        Assert.True(Ok(await client.TestMemoryAsync("eeprom", 0x10, 20)).OriginalRestored);
        Assert.Equal("5A5B5859", Ok(await client.ReadMemoryAsync("eeprom", 0, 4)).HexData);
        Assert.All(boards, b => Assert.Equal(0, b.DacClocksWhileSelected));
    }

    /// <summary>A blank 1K x 16 memory, optionally with an address line that does not reach it.</summary>
    private sealed class FakeWideBus : IParallelBus
    {
        public uint[] Memory { get; } = new uint[1024];

        public int? OpenAddressLine { get; set; }

        public int AddressBits => 10;

        public int DataBits => 16;

        private uint Cell(uint address) => OpenAddressLine is int line ? address & ~(1u << line) : address;

        public ValueTask<Result<IReadOnlyList<string>, JtagError>> FindLineFaultsAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(new Result<IReadOnlyList<string>, JtagError>([]));

        public ValueTask<Result<uint[], JtagError>> ReadAsync(IReadOnlyList<uint> addresses, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new Result<uint[], JtagError>([.. addresses.Select(a => Memory[Cell(a)])]));

        public ValueTask<Result<Unit, JtagError>> WriteAsync(IReadOnlyList<ParallelWord> words, CancellationToken cancellationToken)
        {
            foreach (ParallelWord w in words)
                Memory[Cell(w.Address)] = w.Data;
            return ValueTask.FromResult(new Result<Unit, JtagError>(Unit.Value));
        }
    }

    /// <summary>An I2C memory; an EEPROM is busy for a few polls after each write, SRAM and FRAM never are.</summary>
    private sealed class FakeI2cMemory(bool twoAddressBytes, bool isEeprom) : II2cBus
    {
        private readonly byte[] memory = new byte[0x1_0000];
        private int busy;

        public List<string> Writes { get; } = [];

        public ValueTask<Result<I2cIdleState, JtagError>> SampleBusIdleAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(new Result<I2cIdleState, JtagError>(new I2cIdleState(true, true)));

        public ValueTask<Result<bool, JtagError>> ProbeAddressAsync(byte address7, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new Result<bool, JtagError>(--busy < 0));

        public ValueTask<Result<byte[], JtagError>> WriteReadAsync(byte address7, ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
        {
            byte[] t = tx.ToArray();
            int header = twoAddressBytes ? 2 : 1;
            int at = twoAddressBytes ? (t[0] << 8) | t[1] : ((address7 & 7) << 8) | t[0];
            if (t.Length > header)
            {
                Writes.Add($"{address7:X2}:{Convert.ToHexString(t)}");
                t[header..].CopyTo(memory, at);
                busy = isEeprom ? 3 : 0;
            }

            return ValueTask.FromResult(new Result<byte[], JtagError>(memory.AsSpan(at, rxLength).ToArray()));
        }
    }

    /// <summary>Answers from a function and records what was sent.</summary>
    private class ScriptedBus(Func<byte[], byte[]> answer) : ISpiBus
    {
        public List<string> Sent { get; } = [];

        public ValueTask<Result<bool, JtagError>> SampleMisoIdleAsync(CancellationToken cancellationToken) => ValueTask.FromResult(new Result<bool, JtagError>(true));

        public ValueTask<Result<byte[], JtagError>> TransferAsync(ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
        {
            Sent.Add(Convert.ToHexString(tx.Span));
            byte[] data = answer([.. tx.Span]);
            Assert.True(data.Length >= rxLength);
            return ValueTask.FromResult(new Result<byte[], JtagError>(data[..rxLength]));
        }
    }

    /// <summary>A 256-byte EEPROM with 16-byte pages that wrap, a busy time and a write protect.</summary>
    private sealed class FakeEeprom : ISpiBus
    {
        private readonly byte[] memory = new byte[256];
        private bool writeEnabled;
        private int busy;

        public List<string> Sent { get; } = [];

        public bool Protected { get; set; }

        public int WritesUntilProtected { get; set; } = int.MaxValue;

        public Action? OnWrite { get; set; }

        public ValueTask<Result<bool, JtagError>> SampleMisoIdleAsync(CancellationToken cancellationToken) => ValueTask.FromResult(new Result<bool, JtagError>(true));

        public ValueTask<Result<byte[], JtagError>> TransferAsync(ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
        {
            byte[] t = tx.ToArray();
            Sent.Add(Convert.ToHexString(t));
            byte[] rx = new byte[rxLength];
            switch (t[0])
            {
                case 0x05:
                    rx[0] = (byte)((writeEnabled ? 2 : 0) | (busy > 0 ? 1 : 0));
                    busy = Math.Max(0, busy - 1);
                    break;
                case 0x06:
                    writeEnabled = true;
                    break;
                case 0x04:
                    writeEnabled = false;
                    break;
                case 0x03:
                    memory.AsSpan(t[1], rxLength).CopyTo(rx);
                    break;
                case 0x02:
                    Assert.True(writeEnabled && busy == 0);
                    for (int i = 2; i < t.Length && !Protected; i++)
                        memory[(t[1] & 0xF0) | ((t[1] + i - 2) & 0x0F)] = t[i];
                    Protected |= --WritesUntilProtected == 0;
                    writeEnabled = false;
                    busy = 20;
                    OnWrite?.Invoke();
                    break;
            }

            return ValueTask.FromResult(new Result<byte[], JtagError>(rx));
        }
    }
}
