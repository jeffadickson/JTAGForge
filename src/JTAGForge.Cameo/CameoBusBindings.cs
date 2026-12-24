using Cameo.Runtime.Interop;
using JTAGForge.Buses;
using JTAGForge.Devices;
using RailwayForge;

namespace JTAGForge.CameoJtag;

internal static class CameoInteropHelpers
{
    /// <summary>Recovery guidance is appended because it can hold the only copy of data a failed test could not restore.</summary>
    public static CameoJtagError ToCameoError(JtagError error) =>
        new(error.Code, error is JtagError.OutcomeUnknown unknown ? $"{error.Message} {unknown.Report.Guidance}" : error.Message);

    public static CameoResult<T, CameoJtagError> Fail<T>(string code, string message) =>
        CameoResult<T, CameoJtagError>.Err(new CameoJtagError(code, message));

    /// <summary>Runs an operation to completion on the script's thread and converts its result.</summary>
    public static CameoResult<TOut, CameoJtagError> Run<T, TOut>(ValueTask<Result<T, JtagError>> operation, Func<T, TOut> convert) =>
        operation.AsTask().GetAwaiter().GetResult().TryGetValue(out T? value, out JtagError? error)
            ? CameoResult<TOut, CameoJtagError>.Ok(convert(value))
            : CameoResult<TOut, CameoJtagError>.Err(ToCameoError(error));

    /// <summary>The error for a write without permission, or null when writing is allowed.</summary>
    public static CameoJtagError? WriteDenied(JtagCapabilities granted) =>
        (granted & JtagCapabilities.FlashWrite) == JtagCapabilities.FlashWrite
            ? null
            : new CameoJtagError("UNAUTHORIZED", "Changing stored data requires capability FlashWrite, which was not granted at startup.");

    public static CameoChipCheckResult ToCheck(ChipIntegrityResult r) =>
        new(r.Chip, r.Kind, r.Outcome.ToString(), r.Detail, [.. r.Readings.Select(x => new CameoChipReading(x.Name, x.Hex))]);

    public static Result<byte[], JtagError> ToBytes(int[] values, string paramName)
    {
        ArgumentNullException.ThrowIfNull(values);
        var bytes = new byte[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is < 0 or > 255)
                return new JtagError.Validation(paramName, $"Byte at index {i} must be in 0..255, got {values[i]}.");
            bytes[i] = (byte)values[i];
        }

        return bytes;
    }

    public static int[] ToInts(ReadOnlySpan<byte> bytes)
    {
        var result = new int[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
            result[i] = bytes[i];
        return result;
    }

    public static Result<byte?, JtagError> ToOptionalByte(int value, string paramName)
    {
        if (value < 0)
            return (byte?)null;
        if (value > 255)
            return new JtagError.Validation(paramName, $"Expected byte '{paramName}' must be -1 (any) or 0..255, got {value}.");
        return (byte?)value;
    }
}

/// <summary>
/// Cameo-JTAG host binding for a boundary-scan SPI master (<see cref="ISpiBus"/>).
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public sealed class CameoSpiBus
{
    private readonly ISpiBus bus;
    private readonly JtagCapabilities granted;
    private readonly CancellationToken ct;

    internal CameoSpiBus(ISpiBus bus, JtagCapabilities granted, CancellationToken ct)
    {
        this.bus = bus;
        this.granted = granted;
        this.ct = ct;
    }

    /// <summary>Executes one SPI Mode 0 transfer: sends <paramref name="txBytes"/>, reads <paramref name="rxLength"/> bytes, and releases CS#.</summary>
    [Expose("transfer")]
    public CameoResult<int[], CameoJtagError> Transfer(int[] txBytes, int rxLength = 0)
    {
        if (!CameoInteropHelpers.ToBytes(txBytes, nameof(txBytes)).TryGetValue(out byte[]? tx, out JtagError? byteErr))
            return CameoResult<int[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(byteErr));

        Result<byte[], JtagError> res = bus.TransferAsync(tx, rxLength, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out byte[]? rx, out JtagError? err)
            ? CameoResult<int[], CameoJtagError>.Ok(CameoInteropHelpers.ToInts(rx))
            : CameoResult<int[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Opens the memory on this bus: <c>spiSram</c>, <c>spiFram</c>, <c>spiMram</c>, <c>spiEeprom</c> or <c>spiPsram</c> (check only).</summary>
    [Expose("memory")]
    public CameoResult<CameoChipMemory, CameoJtagError> Memory(string kind, int sizeBytes, int pageBytes = 8) =>
        CameoChipMemory.Open(kind, "spi", sizeBytes, pageBytes, null,
            spec => new SpiMemory(bus, spec), (spec, c) => ChipIntegrityVerifier.VerifySpiAsync(bus, spec, c), granted, ct);

    /// <summary>Samples MISO with chip select released to verify board pull-up continuity.</summary>
    [Expose("sample_idle_miso")]
    public CameoResult<bool, CameoJtagError> SampleIdleMiso()
    {
        Result<bool, JtagError> res = bus.SampleMisoIdleAsync(ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out bool level, out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Ok(level)
            : CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Runs the non-destructive JEDEC SPI NOR copper check (idle MISO, 0x9F ID, 0x05 status, 0x5A SFDP).</summary>
    [Expose("verify_nor")]
    public CameoResult<CameoSpiNorReport, CameoJtagError> VerifyNor(
        int expectedMfg = -1,
        int expectedType = -1,
        int expectedCap = -1,
        bool requireSfdp = true,
        bool expectIdleMisoHigh = true)
    {
        if (!CameoInteropHelpers.ToOptionalByte(expectedMfg, nameof(expectedMfg)).TryGetValue(out byte? mfg, out JtagError? e1))
            return CameoResult<CameoSpiNorReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(e1));
        if (!CameoInteropHelpers.ToOptionalByte(expectedType, nameof(expectedType)).TryGetValue(out byte? memType, out JtagError? e2))
            return CameoResult<CameoSpiNorReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(e2));
        if (!CameoInteropHelpers.ToOptionalByte(expectedCap, nameof(expectedCap)).TryGetValue(out byte? cap, out JtagError? e3))
            return CameoResult<CameoSpiNorReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(e3));

        var expectation = new SpiNorExpectation(mfg, memType, cap, requireSfdp, expectIdleMisoHigh);
        Result<SpiNorCopperReport, JtagError> res = JedecSpiNorVerifier.VerifyAsync(bus, expectation, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out SpiNorCopperReport? r, out JtagError? err)
            ? CameoResult<CameoSpiNorReport, CameoJtagError>.Ok(new CameoSpiNorReport(
                r.ManufacturerId, r.MemoryType, r.CapacityCode, r.StatusRegister, r.SfdpValid, r.SfdpMagic ?? "", r.IdleMisoHigh))
            : CameoResult<CameoSpiNorReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Runs the non-destructive SPI NAND copper check (0xFF reset, 0x9F 0x00 ID, 0x0F 0xC0 status).</summary>
    [Expose("verify_nand")]
    public CameoResult<CameoSpiNandReport, CameoJtagError> VerifyNand(int expectedMfg = -1, int expectedDev = -1)
    {
        if (!CameoInteropHelpers.ToOptionalByte(expectedMfg, nameof(expectedMfg)).TryGetValue(out byte? mfg, out JtagError? e1))
            return CameoResult<CameoSpiNandReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(e1));
        if (!CameoInteropHelpers.ToOptionalByte(expectedDev, nameof(expectedDev)).TryGetValue(out byte? dev, out JtagError? e2))
            return CameoResult<CameoSpiNandReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(e2));

        var expectation = new SpiNandExpectation(mfg, dev);
        Result<SpiNandCopperReport, JtagError> res = SpiNandVerifier.VerifyAsync(bus, expectation, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out SpiNandCopperReport? r, out JtagError? err)
            ? CameoResult<CameoSpiNandReport, CameoJtagError>.Ok(new CameoSpiNandReport(r.ManufacturerId, r.DeviceId, r.StatusFeature))
            : CameoResult<CameoSpiNandReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Reads <paramref name="length"/> bytes from JEDEC SPI NOR starting at 24-bit <paramref name="address"/> (non-destructive).</summary>
    [Expose("read_nor")]
    public CameoResult<int[], CameoJtagError> ReadNor(int address, int length)
    {
        if (address < 0)
            return CameoResult<int[], CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"Address must be non-negative, got {address}."));
        Result<byte[], JtagError> res = SpiNorProgrammer.ReadAsync(bus, (uint)address, length, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out byte[]? rx, out JtagError? err)
            ? CameoResult<int[], CameoJtagError>.Ok(CameoInteropHelpers.ToInts(rx))
            : CameoResult<int[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Erases (optional), programs, and verifies JEDEC SPI NOR flash (requires <see cref="JtagCapabilities.FlashWrite"/>).</summary>
    [Expose("program_nor")]
    public CameoResult<CameoSpiNorProgramSummary, CameoJtagError> ProgramNor(int address, int[] dataBytes, bool eraseSectors = true)
    {
        if ((granted & JtagCapabilities.FlashWrite) != JtagCapabilities.FlashWrite)
            return CameoResult<CameoSpiNorProgramSummary, CameoJtagError>.Err(
                new CameoJtagError("UNAUTHORIZED", "Flash programming requires capability FlashWrite, which was not granted at startup."));
        if (address < 0)
            return CameoResult<CameoSpiNorProgramSummary, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"Address must be non-negative, got {address}."));
        if (!CameoInteropHelpers.ToBytes(dataBytes, nameof(dataBytes)).TryGetValue(out byte[]? bytes, out JtagError? byteErr))
            return CameoResult<CameoSpiNorProgramSummary, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(byteErr));

        Result<SpiNorProgramReport, JtagError> res = SpiNorProgrammer.ProgramAndVerifyAsync(bus, (uint)address, bytes, eraseSectors, ct)
            .AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out SpiNorProgramReport? r, out JtagError? err)
            ? CameoResult<CameoSpiNorProgramSummary, CameoJtagError>.Ok(new CameoSpiNorProgramSummary(
                (int)r.Address, r.BytesProgrammed, r.SectorsErased, r.PagesProgrammed, r.Verified))
            : CameoResult<CameoSpiNorProgramSummary, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Reads <paramref name="length"/> bytes from a SPI NAND page (non-destructive).</summary>
    [Expose("read_nand_page")]
    public CameoResult<int[], CameoJtagError> ReadNandPage(int pageAddress, int columnAddress, int length)
    {
        if (pageAddress < 0 || columnAddress is < 0 or > ushort.MaxValue)
            return CameoResult<int[], CameoJtagError>.Err(new CameoJtagError("VALIDATION", "Invalid SPI NAND page or column address."));
        Result<byte[], JtagError> res = SpiNandProgrammer.ReadPageAsync(bus, (uint)pageAddress, (ushort)columnAddress, length, ct)
            .AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out byte[]? rx, out JtagError? err)
            ? CameoResult<int[], CameoJtagError>.Ok(CameoInteropHelpers.ToInts(rx))
            : CameoResult<int[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Erases block (optional), programs a SPI NAND page, and verifies readback (requires <see cref="JtagCapabilities.FlashWrite"/>). Refuses a write-protected part and a block marked bad unless told otherwise.</summary>
    [Expose("program_nand_page")]
    public CameoResult<CameoSpiNandProgramSummary, CameoJtagError> ProgramNandPage(
        int pageAddress, int columnAddress, int[] dataBytes, bool eraseBlock = true, bool unlock = false, bool ignoreBadBlocks = false)
    {
        if ((granted & JtagCapabilities.FlashWrite) != JtagCapabilities.FlashWrite)
            return CameoResult<CameoSpiNandProgramSummary, CameoJtagError>.Err(
                new CameoJtagError("UNAUTHORIZED", "Flash programming requires capability FlashWrite, which was not granted at startup."));
        if (pageAddress < 0 || columnAddress is < 0 or > ushort.MaxValue)
            return CameoResult<CameoSpiNandProgramSummary, CameoJtagError>.Err(new CameoJtagError("VALIDATION", "Invalid SPI NAND page or column address."));
        if (!CameoInteropHelpers.ToBytes(dataBytes, nameof(dataBytes)).TryGetValue(out byte[]? bytes, out JtagError? byteErr))
            return CameoResult<CameoSpiNandProgramSummary, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(byteErr));

        Result<SpiNandProgramReport, JtagError> res = SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, (uint)pageAddress, (ushort)columnAddress, bytes, eraseBlock, unlock, ignoreBadBlocks, ct)
            .AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out SpiNandProgramReport? r, out JtagError? err)
            ? CameoResult<CameoSpiNandProgramSummary, CameoJtagError>.Ok(new CameoSpiNandProgramSummary(
                (int)r.PageAddress, r.ColumnAddress, r.BytesProgrammed, r.BlockErased, r.Verified, r.Unlocked))
            : CameoResult<CameoSpiNandProgramSummary, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }
}

/// <summary>
/// Cameo-JTAG host binding for an 8-bit asynchronous ONFI NAND bus (<see cref="INand8Bus"/>).
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public sealed class CameoNand8Bus
{
    private readonly INand8Bus bus;
    private readonly JtagCapabilities granted;
    private readonly CancellationToken ct;

    internal CameoNand8Bus(INand8Bus bus, JtagCapabilities granted, CancellationToken ct)
    {
        this.bus = bus;
        this.granted = granted;
        this.ct = ct;
    }

    /// <summary>Sends a single ONFI command cycle.</summary>
    [Expose("send_command")]
    public CameoResult<bool, CameoJtagError> SendCommand(int cmd)
    {
        if (cmd is < 0 or > 255)
            return CameoResult<bool, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"Command must be in 0..255, got {cmd}."));
        Result<Unit, JtagError> res = bus.SendCommandAsync((byte)cmd, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetError(out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err))
            : CameoResult<bool, CameoJtagError>.Ok(true);
    }

    /// <summary>Sends one or more ONFI address cycles.</summary>
    [Expose("send_address")]
    public CameoResult<bool, CameoJtagError> SendAddress(int[] addrBytes)
    {
        if (!CameoInteropHelpers.ToBytes(addrBytes, nameof(addrBytes)).TryGetValue(out byte[]? addr, out JtagError? byteErr))
            return CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(byteErr));
        Result<Unit, JtagError> res = bus.SendAddressAsync(addr, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetError(out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err))
            : CameoResult<bool, CameoJtagError>.Ok(true);
    }

    /// <summary>Reads <paramref name="count"/> bytes from the ONFI data bus.</summary>
    [Expose("read_bytes")]
    public CameoResult<int[], CameoJtagError> ReadBytes(int count)
    {
        Result<byte[], JtagError> res = bus.ReadBytesAsync(count, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out byte[]? data, out JtagError? err)
            ? CameoResult<int[], CameoJtagError>.Ok(CameoInteropHelpers.ToInts(data))
            : CameoResult<int[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Writes data cycles, for example feature parameters (requires <see cref="JtagCapabilities.FlashWrite"/>).</summary>
    [Expose("write_bytes")]
    public CameoResult<bool, CameoJtagError> WriteBytes(int[] dataBytes)
    {
        if (CameoInteropHelpers.WriteDenied(granted) is { } denied)
            return CameoResult<bool, CameoJtagError>.Err(denied);
        return CameoInteropHelpers.ToBytes(dataBytes, nameof(dataBytes)).TryGetValue(out byte[]? bytes, out JtagError? error)
            ? CameoInteropHelpers.Run(bus.WriteBytesAsync(bytes, ct), _ => true)
            : CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(error));
    }

    /// <summary>Deselects the chip after a sequence of raw cycles.</summary>
    [Expose("deselect")]
    public CameoResult<bool, CameoJtagError> Deselect() => CameoInteropHelpers.Run(bus.DeassertCeAsync(ct), _ => true);

    /// <summary>Resets the part and reads its organisation from the CRC-checked parameter page.</summary>
    [Expose("geometry")]
    public CameoResult<CameoOnfiNandGeometry, CameoJtagError> Geometry() =>
        CameoInteropHelpers.Run(OnfiNand8Programmer.ReadGeometryAsync(bus, ct), g => new CameoOnfiNandGeometry(
            g.Manufacturer, g.Model, g.PageBytes, g.SpareBytes, g.PagesPerBlock, g.TotalBlocks, g.EccBitsRequired ?? -1));

    /// <summary>Reads raw bytes, continuing into following pages; no ECC is applied.</summary>
    [Expose("read")]
    public CameoResult<int[], CameoJtagError> Read(long page, int column, int length, bool includeSpare = false) =>
        CameoInteropHelpers.Run(OnfiNand8Programmer.ReadAsync(bus, page, column, length, includeSpare, ct), r => CameoInteropHelpers.ToInts(r.Data));

    /// <summary>Erases blocks, refusing blocks marked bad (requires <see cref="JtagCapabilities.FlashWrite"/>). Returns the number erased.</summary>
    [Expose("erase")]
    public CameoResult<int, CameoJtagError> Erase(long firstBlock, int count = 1, bool ignoreBadBlocks = false) =>
        CameoInteropHelpers.WriteDenied(granted) is { } denied
            ? CameoResult<int, CameoJtagError>.Err(denied)
            : CameoInteropHelpers.Run(OnfiNand8Programmer.EraseBlocksAsync(bus, firstBlock, count, ignoreBadBlocks, ct), r => r.BlocksErased);

    /// <summary>Erases the touched blocks (optional), programs and verifies raw bytes (requires <see cref="JtagCapabilities.FlashWrite"/>).</summary>
    [Expose("program")]
    public CameoResult<CameoOnfiNandProgramSummary, CameoJtagError> Program(
        long page, int column, int[] dataBytes, bool eraseBlocks = true, bool includeSpare = false, bool ignoreBadBlocks = false)
    {
        if (CameoInteropHelpers.WriteDenied(granted) is { } denied)
            return CameoResult<CameoOnfiNandProgramSummary, CameoJtagError>.Err(denied);
        return CameoInteropHelpers.ToBytes(dataBytes, nameof(dataBytes)).TryGetValue(out byte[]? bytes, out JtagError? error)
            ? CameoInteropHelpers.Run(OnfiNand8Programmer.ProgramAndVerifyAsync(bus, page, column, bytes, includeSpare, eraseBlocks, ignoreBadBlocks, ct),
                r => new CameoOnfiNandProgramSummary(r.Page, r.Column, r.BytesProgrammed, r.PagesProgrammed, r.BlocksErased, r.OtherPagesErased, r.Verified))
            : CameoResult<CameoOnfiNandProgramSummary, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(error));
    }

    /// <summary>Samples the ONFI R/B# pin (true when ready / high).</summary>
    [Expose("sample_ready_busy")]
    public CameoResult<bool, CameoJtagError> SampleReadyBusy()
    {
        Result<bool, JtagError> res = bus.SampleReadyBusyAsync(ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out bool ready, out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Ok(ready)
            : CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Runs the non-destructive ONFI NAND copper check (0xFF reset, R/B#, ONFI signature, ID, status, CRC-16).</summary>
    [Expose("verify_onfi")]
    public CameoResult<CameoOnfiNandReport, CameoJtagError> VerifyOnfi(
        int expectedMfg = -1,
        int expectedDev = -1,
        bool requireCrc = true,
        bool requireBusyPulse = true)
    {
        if (!CameoInteropHelpers.ToOptionalByte(expectedMfg, nameof(expectedMfg)).TryGetValue(out byte? mfg, out JtagError? e1))
            return CameoResult<CameoOnfiNandReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(e1));
        if (!CameoInteropHelpers.ToOptionalByte(expectedDev, nameof(expectedDev)).TryGetValue(out byte? dev, out JtagError? e2))
            return CameoResult<CameoOnfiNandReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(e2));

        var expectation = new OnfiNandExpectation(mfg, dev, requireCrc, requireBusyPulse);
        Result<OnfiNandCopperReport, JtagError> res = OnfiNand8Verifier.VerifyAsync(bus, expectation, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out OnfiNandCopperReport? r, out JtagError? err)
            ? CameoResult<CameoOnfiNandReport, CameoJtagError>.Ok(new CameoOnfiNandReport(
                r.OnfiSignature, r.ManufacturerId, r.DeviceId, r.StatusRegister,
                r.ReadyBusyObservedReady, r.BusyObserved, r.ParameterPageCrcValid, r.ComputedCrc, r.ExpectedCrc))
            : CameoResult<CameoOnfiNandReport, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }
}

/// <summary>
/// Cameo-JTAG host binding for an open-drain boundary-scan I2C bus (<see cref="II2cBus"/>).
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public sealed class CameoI2cBus
{
    private readonly II2cBus bus;
    private readonly JtagCapabilities granted;
    private readonly CancellationToken ct;

    internal CameoI2cBus(II2cBus bus, JtagCapabilities granted, CancellationToken ct)
    {
        this.bus = bus;
        this.granted = granted;
        this.ct = ct;
    }

    /// <summary>Opens the memory at <paramref name="address7Bit"/>: <c>i2cSram</c>, <c>i2cFram</c> or <c>i2cEeprom</c>.</summary>
    [Expose("memory")]
    public CameoResult<CameoChipMemory, CameoJtagError> Memory(string kind, int address7Bit, int sizeBytes, int pageBytes = 8)
    {
        if (address7Bit is < 0 or > 0x7F)
            return CameoInteropHelpers.Fail<CameoChipMemory>("VALIDATION", $"I2C 7-bit address must be in 0..127, got {address7Bit}.");
        byte address = (byte)address7Bit;
        return CameoChipMemory.Open(kind, "i2c", sizeBytes, pageBytes, address,
            spec => new I2cMemory(bus, address, spec), (spec, c) => ChipIntegrityVerifier.VerifyI2cAsync(bus, address, spec, c), granted, ct);
    }

    /// <summary>Samples released SCL and SDA lines; returns true when both pull up high.</summary>
    [Expose("sample_idle")]
    public CameoResult<bool, CameoJtagError> SampleIdle()
    {
        Result<I2cIdleState, JtagError> res = bus.SampleBusIdleAsync(ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out I2cIdleState? idle, out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Ok(idle.SclHigh && idle.SdaHigh)
            : CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Probes a single 7-bit I2C address and returns true if the target acknowledges.</summary>
    [Expose("probe")]
    public CameoResult<bool, CameoJtagError> Probe(int address7Bit)
    {
        if (address7Bit is < 0 or > 0x7F)
            return CameoResult<bool, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"I2C 7-bit address must be in 0..127, got {address7Bit}."));
        Result<bool, JtagError> res = bus.ProbeAddressAsync((byte)address7Bit, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out bool ack, out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Ok(ack)
            : CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Performs a combined I2C write followed by repeated-START read.</summary>
    [Expose("write_read")]
    public CameoResult<int[], CameoJtagError> WriteRead(int address7Bit, int[] writeBytes, int readCount)
    {
        if (address7Bit is < 0 or > 0x7F)
            return CameoResult<int[], CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"I2C 7-bit address must be in 0..127, got {address7Bit}."));
        if (!CameoInteropHelpers.ToBytes(writeBytes, nameof(writeBytes)).TryGetValue(out byte[]? tx, out JtagError? byteErr))
            return CameoResult<int[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(byteErr));

        Result<byte[], JtagError> res = bus.WriteReadAsync((byte)address7Bit, tx, readCount, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out byte[]? rx, out JtagError? err)
            ? CameoResult<int[], CameoJtagError>.Ok(CameoInteropHelpers.ToInts(rx))
            : CameoResult<int[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Scans the standard 7-bit I2C address range (0x08..0x77), optionally requiring <paramref name="expectedAddresses"/>.</summary>
    [Expose("scan")]
    public CameoResult<CameoI2cScanResult, CameoJtagError> Scan(int[]? expectedAddresses = null)
    {
        byte[]? expected = null;
        if (expectedAddresses is not null && expectedAddresses.Length > 0)
        {
            if (!CameoInteropHelpers.ToBytes(expectedAddresses, nameof(expectedAddresses)).TryGetValue(out expected, out JtagError? byteErr))
                return CameoResult<CameoI2cScanResult, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(byteErr));
        }

        Result<I2cScanReport, JtagError> res = I2cBusScanner.ScanAsync(bus, I2cBusScanner.DefaultAddresses, expected, ct)
            .AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out I2cScanReport? r, out JtagError? err)
            ? CameoResult<CameoI2cScanResult, CameoJtagError>.Ok(new CameoI2cScanResult(
                CameoInteropHelpers.ToInts(r.FoundAddresses.ToArray()), r.ProbedCount, r.SclHighIdle, r.SdaHighIdle))
            : CameoResult<CameoI2cScanResult, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }
}

/// <summary>
/// Cameo-JTAG host binding for a fence-checked boundary-scan GPIO bus (<see cref="IGpioBus"/>).
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public sealed class CameoGpioBus
{
    private readonly IGpioBus bus;
    private readonly CancellationToken ct;

    internal CameoGpioBus(IGpioBus bus, CancellationToken ct)
    {
        this.bus = bus;
        this.ct = ct;
    }

    /// <summary>Drives a pin high or low.</summary>
    [Expose("write_pin")]
    public CameoResult<bool, CameoJtagError> WritePin(string pin, bool high)
    {
        Result<Unit, JtagError> res = bus.WritePinAsync(pin, high, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetError(out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err))
            : CameoResult<bool, CameoJtagError>.Ok(true);
    }

    /// <summary>Releases a pin to Hi-Z.</summary>
    [Expose("release_pin")]
    public CameoResult<bool, CameoJtagError> ReleasePin(string pin)
    {
        Result<Unit, JtagError> res = bus.ReleasePinAsync(pin, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetError(out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err))
            : CameoResult<bool, CameoJtagError>.Ok(true);
    }

    /// <summary>Reads the current logic level of a pin.</summary>
    [Expose("read_pin")]
    public CameoResult<bool, CameoJtagError> ReadPin(string pin)
    {
        Result<bool, JtagError> res = bus.ReadPinAsync(pin, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out bool level, out JtagError? err)
            ? CameoResult<bool, CameoJtagError>.Ok(level)
            : CameoResult<bool, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Pulses a pin active/inactive for <paramref name="cycles"/> cycles and returns observed readback levels.</summary>
    [Expose("pulse_pin")]
    public CameoResult<bool[], CameoJtagError> PulsePin(string pin, bool activeHigh, int cycles = 1)
    {
        Result<IReadOnlyList<bool>, JtagError> res = bus.PulsePinAsync(pin, activeHigh, cycles, ct).AsTask().GetAwaiter().GetResult();
        return res.TryGetValue(out IReadOnlyList<bool>? levels, out JtagError? err)
            ? CameoResult<bool[], CameoJtagError>.Ok([.. levels])
            : CameoResult<bool[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }
}
