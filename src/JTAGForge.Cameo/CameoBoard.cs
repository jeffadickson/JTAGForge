using Cameo.Runtime.Interop;
using JTAGForge.Buses;
using JTAGForge.Devices;
using JTAGForge.Tap;
using RailwayForge;

namespace JTAGForge.CameoJtag;

/// <summary>One chip described by the board file, as scripts see it. At most one of the pin maps is set.</summary>
/// <param name="Name">Name in the board file.</param>
/// <param name="Kind">Chip kind, such as <c>spiFram</c>.</param>
/// <param name="Select">Chip-select pin, or null for I2C.</param>
/// <param name="Holds">Pins held high (true) or low (false) while the chip is used, including other chips' selects.</param>
/// <param name="SizeBytes">Memory size, or 0.</param>
/// <param name="PageBytes">EEPROM write page, or 0.</param>
/// <param name="Address">7-bit I2C address, or null.</param>
/// <param name="Spi">SPI pins.</param>
/// <param name="Nand">Parallel NAND pins.</param>
/// <param name="I2c">I2C pins.</param>
/// <param name="Parallel">Parallel memory pins.</param>
public sealed record class CameoBoardChip(
    string Name,
    string Kind,
    string? Select,
    IReadOnlyDictionary<string, bool> Holds,
    int SizeBytes = 0,
    int PageBytes = 0,
    byte? Address = null,
    SpiPinMap? Spi = null,
    Nand8PinMap? Nand = null,
    I2cPinMap? I2c = null,
    ParallelPinMap? Parallel = null);

/// <summary>Runs the read-only copper check for one named chip, or for all chips when the name is null.</summary>
/// <param name="session">Scan session.</param>
/// <param name="policy">Fence in force, including pins the script has forbidden.</param>
/// <param name="chip">Chip name, or null.</param>
/// <param name="cancellationToken">Cancellation token.</param>
public delegate ValueTask<Result<IReadOnlyList<ChipIntegrityResult>, JtagError>> CameoChipCheck(
    JtagChainSession session, PinSafetyPolicy policy, string? chip, CancellationToken cancellationToken);

/// <summary>
/// The board file's chips, made available to scripts.
/// <satisfies id="JF-LANG-003"/>
/// </summary>
/// <param name="Chips">Described chips.</param>
/// <param name="TapIndex">Device the chips are wired to.</param>
/// <param name="Check">Read-only copper check.</param>
/// <param name="ConfirmTarget">On a real probe, checks that the chain is the declared one before any pin is driven; otherwise null.</param>
public sealed record class CameoBoard(
    IReadOnlyList<CameoBoardChip> Chips,
    int TapIndex,
    CameoChipCheck Check,
    Func<JtagChainSession, CancellationToken, ValueTask<Result<Unit, JtagError>>>? ConfirmTarget = null);

/// <summary>A described chip, exposed to scripts.</summary>
/// <param name="Name">Name in the board file.</param>
/// <param name="Kind">Chip kind.</param>
/// <param name="SizeBytes">Memory size, or 0.</param>
/// <param name="PageBytes">EEPROM write page, or 0.</param>
/// <param name="Address">7-bit I2C address, or -1.</param>
[HostRecord(Name = "BoardChip")]
public sealed record CameoBoardChipInfo(string Name, string Kind, int SizeBytes, int PageBytes, int Address);

/// <summary>One value read during a chip check.</summary>
/// <param name="Name">What was read.</param>
/// <param name="Hex">Bytes in hex.</param>
[HostRecord(Name = "ChipReading")]
public sealed record CameoChipReading(string Name, string Hex);

/// <summary>Result of checking one chip.</summary>
/// <param name="Chip">Chip name.</param>
/// <param name="Kind">Chip kind.</param>
/// <param name="Outcome"><c>Pass</c>, <c>Fail</c>, <c>Inconclusive</c> or <c>NotTested</c>.</param>
/// <param name="Detail">What it means.</param>
/// <param name="Readings">Everything that was read.</param>
[HostRecord(Name = "ChipCheck")]
public sealed record CameoChipCheckResult(string Chip, string Kind, string Outcome, string Detail, CameoChipReading[] Readings);

/// <summary>Result of <c>jtag.check_chips</c>.</summary>
/// <param name="Passed">Chips that answered correctly.</param>
/// <param name="Failed">Chips that did not.</param>
/// <param name="Inconclusive">Chips whose answer could also come from a stuck line.</param>
/// <param name="NotTested">Chips that are only kept deselected.</param>
/// <param name="Chips">Result per chip.</param>
[HostRecord(Name = "ChipCheckReport")]
public sealed record CameoChipCheckReport(int Passed, int Failed, int Inconclusive, int NotTested, CameoChipCheckResult[] Chips);

/// <summary>Result of a memory pattern test.</summary>
/// <param name="BytesTested">Bytes tested.</param>
/// <param name="AddressLinesProven">Address lines proven (parallel memories only).</param>
/// <param name="OriginalRestored">True when the previous contents were put back and verified.</param>
[HostRecord(Name = "MemoryTestSummary")]
public sealed record CameoMemoryTestSummary(int BytesTested, int AddressLinesProven, bool OriginalRestored);

/// <summary>Array organisation of a parallel NAND.</summary>
/// <param name="Manufacturer">Manufacturer text.</param>
/// <param name="Model">Model text.</param>
/// <param name="PageBytes">Data bytes per page.</param>
/// <param name="SpareBytes">Spare bytes per page.</param>
/// <param name="PagesPerBlock">Pages per block.</param>
/// <param name="TotalBlocks">Blocks in the device.</param>
/// <param name="EccBitsRequired">ECC bits needed per 512 bytes, or -1 when the part does not say here.</param>
[HostRecord(Name = "OnfiNandGeometry")]
public sealed record CameoOnfiNandGeometry(
    string Manufacturer, string Model, int PageBytes, int SpareBytes, int PagesPerBlock, long TotalBlocks, int EccBitsRequired);

/// <summary>Result of programming a parallel NAND.</summary>
/// <param name="Page">First page.</param>
/// <param name="Column">Byte offset in the first page.</param>
/// <param name="BytesProgrammed">Bytes written and verified.</param>
/// <param name="PagesProgrammed">Pages programmed.</param>
/// <param name="BlocksErased">Blocks erased first.</param>
/// <param name="OtherPagesErased">Pages in those blocks left blank; earlier contents are gone.</param>
/// <param name="Verified">True when readback matched.</param>
[HostRecord(Name = "OnfiNandProgramSummary")]
public sealed record CameoOnfiNandProgramSummary(
    long Page, int Column, int BytesProgrammed, int PagesProgrammed, int BlocksErased, long OtherPagesErased, bool Verified);

/// <summary>
/// A RAM, FRAM, MRAM or EEPROM opened by a script. Uses the same code as the <c>memory.*</c> commands, so writes are verified and
/// a test always restores the contents, even if the script runs out of steps.
/// <satisfies id="JF-LANG-003"/>
/// <satisfies id="JF-DEV-005"/>
/// </summary>
public sealed class CameoChipMemory
{
    private readonly ChipMemory memory;
    private readonly Func<CancellationToken, ValueTask<Result<ChipIntegrityResult, JtagError>>> check;
    private readonly JtagCapabilities granted;
    private readonly CancellationToken ct;

    internal CameoChipMemory(
        ChipMemory memory, Func<CancellationToken, ValueTask<Result<ChipIntegrityResult, JtagError>>> check, JtagCapabilities granted, CancellationToken ct)
    {
        this.memory = memory;
        this.check = check;
        this.granted = granted;
        this.ct = ct;
    }

    /// <summary>Checks the wiring without changing stored data.</summary>
    [Expose("check")]
    public CameoResult<CameoChipCheckResult, CameoJtagError> Check() => CameoInteropHelpers.Run(check(ct), CameoInteropHelpers.ToCheck);

    /// <summary>Reads bytes.</summary>
    [Expose("read")]
    public CameoResult<int[], CameoJtagError> Read(int address, int length) => address < 0
        ? CameoInteropHelpers.Fail<int[]>("VALIDATION", "The address must not be negative.")
        : CameoInteropHelpers.Run(memory.ReadAsync((uint)address, length, ct), b => CameoInteropHelpers.ToInts(b));

    /// <summary>Writes and verifies bytes (requires <see cref="JtagCapabilities.FlashWrite"/>). Returns the number written.</summary>
    [Expose("write")]
    public CameoResult<int, CameoJtagError> Write(int address, int[] dataBytes)
    {
        if (CameoInteropHelpers.WriteDenied(granted) is { } denied)
            return CameoResult<int, CameoJtagError>.Err(denied);
        if (address < 0)
            return CameoInteropHelpers.Fail<int>("VALIDATION", "The address must not be negative.");
        return CameoInteropHelpers.ToBytes(dataBytes, nameof(dataBytes)).TryGetValue(out byte[]? bytes, out JtagError? error)
            ? CameoInteropHelpers.Run(memory.WriteAndVerifyAsync((uint)address, bytes, ct), r => r.BytesWritten)
            : CameoResult<int, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(error));
    }

    /// <summary>Tests an area with patterns, then restores its contents (requires <see cref="JtagCapabilities.FlashWrite"/>).</summary>
    [Expose("test")]
    public CameoResult<CameoMemoryTestSummary, CameoJtagError> Test(int address = 0, int length = 32)
    {
        if (CameoInteropHelpers.WriteDenied(granted) is { } denied)
            return CameoResult<CameoMemoryTestSummary, CameoJtagError>.Err(denied);
        return address < 0
            ? CameoInteropHelpers.Fail<CameoMemoryTestSummary>("VALIDATION", "The address must not be negative.")
            : CameoInteropHelpers.Run(memory.TestAsync((uint)address, length, ct), r => new CameoMemoryTestSummary(r.BytesTested, r.AddressLinesProven, r.OriginalRestored));
    }

    /// <summary>Opens a memory after checking that its kind belongs on this bus and its size can be addressed.</summary>
    internal static CameoResult<CameoChipMemory, CameoJtagError> Open(
        string kind, string busPrefix, int sizeBytes, int pageBytes, byte? address, Func<ChipSpec, ChipMemory> open,
        Func<ChipSpec, CancellationToken, ValueTask<Result<ChipIntegrityResult, JtagError>>> check, JtagCapabilities granted, CancellationToken ct)
    {
        if (kind is null || !kind.StartsWith(busPrefix, StringComparison.OrdinalIgnoreCase)
            || !Enum.TryParse(kind, ignoreCase: true, out ChipKind parsed) || !(ChipMemory.IsSupported(parsed) || parsed == ChipKind.SpiPsram))
        {
            string known = string.Join(", ", Enum.GetNames<ChipKind>().Where(n => n.StartsWith(busPrefix, StringComparison.OrdinalIgnoreCase)
                && (ChipMemory.IsSupported(Enum.Parse<ChipKind>(n)) || n == nameof(ChipKind.SpiPsram))).Select(n => char.ToLowerInvariant(n[0]) + n[1..]));
            return CameoInteropHelpers.Fail<CameoChipMemory>("VALIDATION", $"'{kind}' is not one of {known}.");
        }

        var spec = new ChipSpec(kind, parsed, SizeBytes: sizeBytes, PageBytes: pageBytes);
        if (ChipMemory.FindLayoutProblem(spec, address) is var (field, message))
            return CameoInteropHelpers.Fail<CameoChipMemory>("VALIDATION", $"{field}: {message}");
        return CameoResult<CameoChipMemory, CameoJtagError>.Ok(new CameoChipMemory(open(spec), c => check(spec, c), granted, ct));
    }
}

/// <summary>
/// Cameo-JTAG binding for an asynchronous parallel memory bus. Addresses count words.
/// <satisfies id="JF-LANG-003"/>
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public sealed class CameoParallelBus
{
    private readonly IParallelBus bus;
    private readonly JtagCapabilities granted;
    private readonly CancellationToken ct;

    internal CameoParallelBus(IParallelBus bus, JtagCapabilities granted, CancellationToken ct)
    {
        this.bus = bus;
        this.granted = granted;
        this.ct = ct;
    }

    /// <summary>Number of address pins.</summary>
    [Expose("address_bits")]
    public int AddressBits() => bus.AddressBits;

    /// <summary>Number of data pins.</summary>
    [Expose("data_bits")]
    public int DataBits() => bus.DataBits;

    /// <summary>With the chip deselected, finds stuck and shorted lines. An empty list means none; opens need a memory test.</summary>
    [Expose("find_line_faults")]
    public CameoResult<string[], CameoJtagError> FindLineFaults() => CameoInteropHelpers.Run(bus.FindLineFaultsAsync(ct), f => f.ToArray());

    /// <summary>Reads one word per address.</summary>
    [Expose("read_words")]
    public CameoResult<long[], CameoJtagError> ReadWords(int[] addresses) => Array.Exists(addresses, a => !InRange(a))
        ? CameoInteropHelpers.Fail<long[]>("VALIDATION", $"Word addresses must be 0 to {(1 << bus.AddressBits) - 1}.")
        : CameoInteropHelpers.Run(bus.ReadAsync([.. addresses.Select(a => (uint)a)], ct), w => w.Select(v => (long)v).ToArray());

    /// <summary>Writes words without verifying them (requires <see cref="JtagCapabilities.FlashWrite"/>).</summary>
    [Expose("write_words")]
    public CameoResult<bool, CameoJtagError> WriteWords(int[] addresses, int[] words)
    {
        if (CameoInteropHelpers.WriteDenied(granted) is { } denied)
            return CameoResult<bool, CameoJtagError>.Err(denied);
        if (addresses.Length == 0 || addresses.Length != words.Length)
            return CameoInteropHelpers.Fail<bool>("VALIDATION", "Give one word per address.");
        if (Array.Exists(addresses, a => !InRange(a)) || Array.Exists(words, w => w < 0 || w >= 1 << bus.DataBits))
            return CameoInteropHelpers.Fail<bool>("VALIDATION", "An address or word does not fit the bus.");
        return CameoInteropHelpers.Run(bus.WriteAsync([.. addresses.Zip(words, (a, w) => new ParallelWord((uint)a, (uint)w))], ct), _ => true);
    }

    /// <summary>Opens the memory on this bus: <c>parallelSram</c>, <c>parallelFram</c> or <c>parallelMram</c>.</summary>
    [Expose("memory")]
    public CameoResult<CameoChipMemory, CameoJtagError> Memory(string kind) =>
        CameoChipMemory.Open(kind, "parallel", (1 << bus.AddressBits) * (bus.DataBits / 8), 8, null,
            spec => new ParallelMemory(bus, spec), (spec, c) => ChipIntegrityVerifier.VerifyParallelAsync(bus, spec, c), granted, ct);

    private bool InRange(int address) => address >= 0 && address < 1 << bus.AddressBits;
}
