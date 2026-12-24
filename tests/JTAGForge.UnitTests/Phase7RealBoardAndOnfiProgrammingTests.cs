using System.Text.Json.Nodes;
using JTAGForge.Buses;
using JTAGForge.Commands;
using JTAGForge.Devices;
using JTAGForge.Netlist;
using JTAGForge.Sdk;
using JTAGForge.Simulation;
using JTAGForge.Tap;
using RailwayForge;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// Copper and flash commands on a hardware host (board-file wiring over a TCP XVC probe to a simulated board), and parallel
/// ONFI NAND erase/program/read. This is simulated evidence, not a physical bench result.
/// </summary>
public class Phase7RealBoardAndOnfiProgrammingTests
{
    private const JtagCapabilities Drive = JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive;
    private const JtagCapabilities Write = Drive | JtagCapabilities.FlashWrite;

    private static string BoardPath => Path.Combine(AppContext.BaseDirectory, "boards", "copper-bench-example.json");

    private static byte[] Pattern(int length, int seed = 7) => [.. Enumerable.Range(0, length).Select(i => (byte)((i * 31) + (i >> 8) + seed))];

    private static string WriteTemp(string directory, string name, string text)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string BenchBsdl(string directory)
    {
        using Stream s = typeof(VirtualPcbBoard).Assembly.GetManifestResourceStream("fpga_copper_bench.bsd")!;
        using var reader = new StreamReader(s);
        return WriteTemp(directory, "bench.bsd", reader.ReadToEnd());
    }

    internal sealed class Bench : IDisposable
    {
        private readonly Phase6HardwareAndTangDockTests.LoopbackXvcServer server;

        public Bench()
        {
            Directory = System.IO.Directory.CreateTempSubdirectory("jtagforge-test-").FullName;
            server = new(Ok(VirtualPcbBoard.CreateCopperBench()).Transport);
        }

        public string Directory { get; }

        public Result<JtagHostContext, JtagError> Host(JtagCapabilities granted, string? boardJson = null, bool bsdl = true) =>
            JtagHostContext.FromHardwareConfig(
                $"xvc://127.0.0.1:{server.Port}", bsdl ? BenchBsdl(Directory) : null,
                boardJson is null ? BoardPath : WriteTemp(Directory, "board.json", boardJson), granted)
            .Map(h => h with { WorkspaceRoot = Directory });

        public void Dispose()
        {
            server.Dispose();
            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }

    /// <verifies id="JF-DEV-004"/>
    [Fact]
    public async Task Copper_commands_run_on_a_hardware_probe_from_board_file_wiring()
    {
        using var bench = new Bench();
        JtagHostContext host = Ok(bench.Host(Drive));
        Assert.False(host.IsSimulated);
        var client = new JtagForgeClient(host);

        Assert.Equal((byte)0xEF, Ok(await client.VerifySpiNorAsync()).Report.ManufacturerId);
        Assert.Equal((byte)0xAA, Ok(await client.VerifySpiNandAsync()).DeviceId);
        Assert.Equal("ONFI", Ok(await client.VerifyOnfiNandAsync()).OnfiSignature);
        Assert.Equal([(byte)0x50], Ok(await client.ScanI2cAsync()).FoundAddresses);

        Assert.IsType<JtagError.Validation>(Err(await client.VerifyOnfiNandAsync("open:G1")));
        Assert.IsType<JtagError.Unauthorized>(Err(await client.ProgramSpiNorAsync(0, [1])));
    }

    /// <verifies id="JF-DEV-004"/>
    [Fact]
    public async Task Flash_written_by_one_hardware_command_is_seen_by_the_next()
    {
        using var bench = new Bench();
        var client = new JtagForgeClient(Ok(bench.Host(Write)));

        Assert.True(Ok(await client.ProgramSpiNorAsync(0x1000, [0xDE, 0xAD])).Verified);
        Assert.True(Ok(await client.ProgramSpiNandPageAsync(1, 0, [0xBE, 0xEF])).Verified);

        byte[] data = Pattern(40);
        OnfiNandProgramReport programmed = Ok(await client.ProgramOnfiNandAsync(65, 100, data));
        Assert.Equal((1, 1, 63L), (programmed.PagesProgrammed, programmed.BlocksErased, programmed.OtherPagesErased));
        Assert.Equal(data, Ok(await client.ReadOnfiNandAsync(65, 100, data.Length)).Data);

        Assert.Equal(1, Ok(await client.EraseOnfiNandAsync(1)).BlocksErased);
        Assert.All(Ok(await client.ReadOnfiNandAsync(65, 100, data.Length)).Data, b => Assert.Equal((byte)0xFF, b));
    }

    /// <verifies id="JF-DEV-004"/>
    /// <verifies id="JF-SAFE-001"/>
    [Fact]
    public async Task Hardware_commands_refuse_an_unexpected_chain_or_missing_configuration()
    {
        using var bench = new Bench();
        string json = File.ReadAllText(BoardPath);

        var wrongId = new JtagForgeClient(Ok(bench.Host(Drive, json.Replace("0x0000081B", "0x0000181B"))));
        Assert.Contains("no pin was driven", Assert.IsType<JtagError.DeviceMismatch>(Err(await wrongId.VerifyOnfiNandAsync())).Message);

        // Only the revision nibble differs, which is the same part.
        var revision = new JtagForgeClient(Ok(bench.Host(Drive, json.Replace("0x0000081B", "0x3000081B"))));
        Assert.True((await revision.VerifyOnfiNandAsync()).IsOk);

        var noBsdl = new JtagForgeClient(Ok(bench.Host(Drive, bsdl: false)));
        Assert.Contains("--bsdl", Err(await noBsdl.VerifyOnfiNandAsync()).Message);

        var noDevices = new JtagForgeClient(Ok(bench.Host(Drive, """{"name":"bare"}""")));
        Assert.Contains("devices.onfiNand", Err(await noDevices.VerifyOnfiNandAsync()).Message);
    }

    /// <verifies id="JF-DEV-004"/>
    /// <verifies id="JF-SAFE-002"/>
    [Theory]
    [InlineData("\"cle\": \"B12\"", "\"clee\": \"B12\"", "clee")]                       // misspelt key
    [InlineData("\"cle\": \"B12\", ", "", "devices.onfiNand.cle")]                       // missing pin
    [InlineData("\"cle\": \"B12\"", "\"cle\": \"Z99\"", "not a boundary-scan pin")]
    [InlineData("\"cle\": \"B12\"", "\"cle\": \"C12\"", "already used")]
    [InlineData("\"cle\": \"B12\"", "\"cle\": \"NAND_ALE\"", "already used")]            // same pin under its port name
    [InlineData("\"cle\": \"B12\"", "\"cle\": \"M1\"", "forbidden")]
    [InlineData("\"cle\": \"B12\"", "\"cle\": \"K15\"", "no output cell")]               // input-only pin
    [InlineData("\"G2\", \"G1\"", "\"G2\"", "eight data pins")]
    [InlineData("\"hold\": { \"L15\": \"high\" }", "\"hold\": { \"M1\": \"high\" }", "forbidden")]
    [InlineData("\"hold\": { \"L15\": \"high\" }", "\"hold\": { \"L15\": \"1\" }", "\"high\" or \"low\"")]
    [InlineData("\"2CF1\"", "\"2C\"", "2 hex bytes")]
    [InlineData("\"0x50\"", "\"0x90\"", "7-bit")]
    public void Bad_board_wiring_is_rejected_at_startup(string from, string to, string expected)
    {
        using var bench = new Bench();
        string json = File.ReadAllText(BoardPath);
        Assert.Contains(from, json);
        JtagError error = Err(bench.Host(Drive, json.Replace(from, to)));
        Assert.Contains(expected, Assert.IsType<JtagError.Validation>(error).Message);
    }

    /// <verifies id="JF-DEV-004"/>
    [Fact]
    public async Task Onfi_program_spans_pages_and_blocks_and_carries_spare_bytes()
    {
        CopperRig r = CopperRig.Create();
        BsdlNand8Bus bus = r.OnfiBus();
        var ct = CancellationToken.None;

        OnfiNandGeometry g = Ok(await OnfiNand8Programmer.ReadGeometryAsync(bus, ct));
        Assert.Equal((2048, 64, 64, 1024L, 1), (g.PageBytes, g.SpareBytes, g.PagesPerBlock, g.TotalBlocks, g.EccBitsRequired));

        // Last page of block 0 into the first page of block 1.
        byte[] data = Pattern(2500);
        OnfiNandProgramReport p = Ok(await OnfiNand8Programmer.ProgramAndVerifyAsync(bus, 63, 0, data, false, true, false, ct));
        Assert.Equal((2, 2, 126L), (p.PagesProgrammed, p.BlocksErased, p.OtherPagesErased));
        Assert.Equal(data, Ok(await OnfiNand8Programmer.ReadAsync(bus, 63, 0, data.Length, false, ct)).Data);

        byte[] raw = Pattern(2048 + 64, seed: 3);
        raw[2048] = 0xFF; // Keep the bad-block marker position clean.
        Ok(await OnfiNand8Programmer.ProgramAndVerifyAsync(bus, 128, 0, raw, true, true, false, ct));
        Assert.Equal(raw, Ok(await OnfiNand8Programmer.ReadAsync(bus, 128, 0, raw.Length, true, ct)).Data);
        Assert.Equal(raw[..2048], Ok(await OnfiNand8Programmer.ReadAsync(bus, 128, 0, 2048, false, ct)).Data);
    }

    /// <verifies id="JF-DEV-004"/>
    [Fact]
    public async Task Onfi_refuses_bad_blocks_bad_ranges_and_reports_unerased_or_failed_pages()
    {
        BsdlNand8Bus bus = CopperRig.Create().OnfiBus();
        var ct = CancellationToken.None;

        Assert.Contains("marked bad", Err(await OnfiNand8Programmer.EraseBlocksAsync(bus, 1022, 2, false, ct)).Message);
        Assert.Contains("marked bad", Err(await OnfiNand8Programmer.ProgramAndVerifyAsync(bus, 1023 * 64, 0, new byte[] { 1 }, false, false, false, ct)).Message);
        Assert.Contains("erase of block 1023 failed", Err(await OnfiNand8Programmer.EraseBlocksAsync(bus, 1023, 1, true, ct)).Message);

        Assert.IsType<JtagError.Validation>(Err(await OnfiNand8Programmer.EraseBlocksAsync(bus, 1024, 1, false, ct)));
        Assert.IsType<JtagError.Validation>(Err(await OnfiNand8Programmer.ReadAsync(bus, 0, 2048, 1, false, ct)));
        Assert.IsType<JtagError.Validation>(Err(await OnfiNand8Programmer.ReadAsync(bus, 1024 * 64 - 1, 0, 2049, false, ct)));

        Ok(await OnfiNand8Programmer.ProgramAndVerifyAsync(bus, 0, 0, new byte[] { 0x0F }, false, true, false, ct));
        Assert.Contains("4 bit(s)", Err(await OnfiNand8Programmer.ProgramAndVerifyAsync(bus, 0, 0, new byte[] { 0xFF }, false, false, false, ct)).Message);
    }

    /// <verifies id="JF-DEV-004"/>
    [Theory]
    [InlineData("stuck0:NAND_IO(3)")]
    [InlineData("open:NAND_ALE")]
    [InlineData("short:NAND_IO(0):NAND_IO(1)")]
    public async Task Onfi_copper_faults_stop_a_program_before_the_array_is_touched(string fault)
    {
        var bus = new SpyBus(CopperRig.Create(fault).OnfiBus());
        Assert.True((await OnfiNand8Programmer.ProgramAndVerifyAsync(bus, 0, 0, new byte[] { 1 }, false, true, false, CancellationToken.None)).IsError);
        Assert.DoesNotContain((byte)0xD0, bus.Commands);
        Assert.DoesNotContain((byte)0x10, bus.Commands);
    }

    /// <verifies id="JF-DEV-004"/>
    /// <verifies id="JF-RAIL-002"/>
    [Fact]
    public async Task Onfi_write_protect_timeout_and_cancellation_are_reported_for_what_they_are()
    {
        var protectedBus = new SpyBus(CopperRig.Create().OnfiBus()) { Status = 0x60 };
        Assert.Contains("WP#", Err(await OnfiNand8Programmer.EraseBlocksAsync(protectedBus, 0, 1, false, CancellationToken.None)).Message);
        Assert.DoesNotContain((byte)0xD0, protectedBus.Commands);

        // R/B# looks ready but the status register never does, as with an open R/B# pulled high.
        var busyBus = new SpyBus(CopperRig.Create().OnfiBus()) { Status = 0x80 };
        Assert.IsType<JtagError.OutcomeUnknown>(Err(await OnfiNand8Programmer.EraseBlocksAsync(busyBus, 0, 1, false, CancellationToken.None)));

        using var cts = new CancellationTokenSource();
        var cancelBus = new SpyBus(CopperRig.Create().OnfiBus()) { OnCommand = c => { if (c == 0xD0) cts.Cancel(); } };
        JtagError stopped = Err(await OnfiNand8Programmer.EraseBlocksAsync(cancelBus, 0, 2, false, cts.Token));
        Assert.Contains("before block 1", Assert.IsType<JtagError.OutcomeUnknown>(stopped).Message);
    }

    /// <verifies id="JF-DEV-004"/>
    [Fact]
    public void Row_address_keeps_page_block_and_lun_in_separate_bit_fields()
    {
        var g = new OnfiNandGeometry("M", "D", 2048, 64, PagesPerBlock: 96, BlocksPerLun: 1000, Luns: 2, ColumnCycles: 2, RowCycles: 3, EccBitsRequired: 1);
        long page = (((1000 + 5) * 96L) + 7); // LUN 1, block 5, page 7: 7 page bits, 10 block bits
        int row = 7 | (5 << 7) | (1 << 17);
        Assert.Equal([0x34, 0x02, (byte)row, (byte)(row >> 8), (byte)(row >> 16)], g.Address(page, 0x0234));
    }

    /// <verifies id="JF-DEV-004"/>
    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public async Task Onfi_flash_commands_handle_files_and_capabilities()
    {
        using var bench = new Bench();
        var registry = new JtagCommandRegistry(Ok(bench.Host(Write)));
        byte[] image = Pattern(64);
        File.WriteAllBytes(Path.Combine(bench.Directory, "image.bin"), image);

        Ok(await registry.InvokeAsync("flash.program_onfi_nand", new Dictionary<string, string> { ["page"] = "0x40", ["path"] = "image.bin" }));
        var read = new Dictionary<string, string> { ["page"] = "64", ["length"] = "64", ["outPath"] = "dump.bin" };
        JsonNode result = JsonNode.Parse(Ok(await registry.InvokeAsync("flash.read_onfi_nand", read)))!;
        Assert.Equal(2048, result["geometry"]!["pageBytes"]!.GetValue<int>());
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(bench.Directory, "dump.bin")));

        Assert.Contains("already exists", Err(await registry.InvokeAsync("flash.read_onfi_nand", read)).Message);
        read["outPath"] = "../dump.bin";
        Assert.Contains("outside the workspace", Err(await registry.InvokeAsync("flash.read_onfi_nand", read)).Message);

        var readOnly = new JtagCommandRegistry(Ok(bench.Host(JtagCapabilities.ReadOnly)));
        Assert.IsType<JtagError.Unauthorized>(Err(await readOnly.InvokeAsync("flash.read_onfi_nand", new Dictionary<string, string> { ["page"] = "0", ["length"] = "1" })));
        var driveOnly = new JtagCommandRegistry(Ok(bench.Host(Drive)));
        Assert.IsType<JtagError.Unauthorized>(Err(await driveOnly.InvokeAsync("flash.erase_onfi_nand", new Dictionary<string, string> { ["block"] = "0" })));
        Assert.IsType<JtagError.Unauthorized>(Err(await driveOnly.InvokeAsync("flash.program_onfi_nand", new Dictionary<string, string> { ["page"] = "0", ["hexData"] = "00" })));
    }

    /// <summary>Records commands and can override the status register.</summary>
    private sealed class SpyBus(INand8Bus inner) : INand8Bus
    {
        private byte last;

        public List<byte> Commands { get; } = [];

        public byte? Status { get; init; }

        public Action<byte>? OnCommand { get; init; }

        public ValueTask<Result<bool, JtagError>> SampleReadyBusyAsync(CancellationToken cancellationToken) => inner.SampleReadyBusyAsync(cancellationToken);

        public ValueTask<Result<Unit, JtagError>> SendCommandAsync(byte command, CancellationToken cancellationToken)
        {
            Commands.Add(last = command);
            OnCommand?.Invoke(command);
            return inner.SendCommandAsync(command, cancellationToken);
        }

        public ValueTask<Result<Unit, JtagError>> SendAddressAsync(ReadOnlyMemory<byte> address, CancellationToken cancellationToken) => inner.SendAddressAsync(address, cancellationToken);

        public async ValueTask<Result<byte[], JtagError>> ReadBytesAsync(int count, CancellationToken cancellationToken) =>
            last == 0x70 && Status is byte s ? new byte[] { s } : await inner.ReadBytesAsync(count, cancellationToken);

        public ValueTask<Result<Unit, JtagError>> WriteBytesAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => inner.WriteBytesAsync(data, cancellationToken);

        public ValueTask<Result<Unit, JtagError>> DeassertCeAsync(CancellationToken cancellationToken) => inner.DeassertCeAsync(cancellationToken);
    }
}
