using System.Numerics;
using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>Result of reading a memory.</summary>
/// <param name="Chip">Chip name.</param>
/// <param name="Address">First byte address.</param>
/// <param name="HexData">Bytes in hex.</param>
public sealed record class MemoryReadReport(string Chip, uint Address, string HexData);

/// <summary>Result of writing a memory.</summary>
/// <param name="Chip">Chip name.</param>
/// <param name="Address">First byte address.</param>
/// <param name="BytesWritten">Bytes written.</param>
/// <param name="Verified">True when readback matched.</param>
public sealed record class MemoryWriteReport(string Chip, uint Address, int BytesWritten, bool Verified);

/// <summary>Result of a write/read memory test.</summary>
/// <param name="Chip">Chip name.</param>
/// <param name="Address">First byte address of the tested area.</param>
/// <param name="BytesTested">Bytes tested, each with a pattern and its complement, including any bytes that prove address lines.</param>
/// <param name="AddressLinesProven">Address lines proven to select different locations (parallel memories only).</param>
/// <param name="OriginalRestored">True when the previous contents were written back and verified.</param>
public sealed record class MemoryTestReport(string Chip, uint Address, int BytesTested, int AddressLinesProven, bool OriginalRestored);

/// <summary>
/// A RAM, FRAM, MRAM or EEPROM that can be read, written and tested, whatever bus it is on. Addresses are byte addresses.
/// PSRAM is refused: it cannot refresh while selected, and a boundary-scan access keeps it selected far longer than it allows.
/// <satisfies id="JF-DEV-005"/>
/// </summary>
public abstract class ChipMemory
{
    /// <summary>Largest single read or write.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>Largest memory test; small enough to report the original contents if the test is interrupted.</summary>
    public const int MaxTestBytes = 256;

    private protected ChipMemory(ChipSpec chip)
    {
        ArgumentNullException.ThrowIfNull(chip);
        Chip = chip;
    }

    /// <summary>The chip.</summary>
    protected ChipSpec Chip { get; }

    /// <summary>Bytes per bus word; addresses and lengths must be multiples of it.</summary>
    private protected virtual int WordBytes => 1;

    /// <summary>Byte addresses that differ in one address line each, starting with 0, or empty when there are no address pins.</summary>
    private protected virtual IReadOnlyList<uint> AddressProbes => [];

    private protected abstract ValueTask<Result<byte[], JtagError>> ReadRawAsync(uint address, int length, CancellationToken ct);

    /// <summary>Writes. Cancellation is honoured only between transfers.</summary>
    private protected abstract ValueTask<Result<Unit, JtagError>> WriteRawAsync(uint address, ReadOnlyMemory<byte> data, CancellationToken ct);

    private protected abstract ValueTask<Result<ChipIntegrityResult, JtagError>> CheckAsync(CancellationToken ct);

    /// <summary>True when <paramref name="kind"/> can be read and written.</summary>
    public static bool IsSupported(ChipKind kind) =>
        kind is ChipKind.SpiSram or ChipKind.SpiFram or ChipKind.SpiMram or ChipKind.SpiEeprom
            or ChipKind.I2cSram or ChipKind.I2cFram or ChipKind.I2cEeprom
            or ChipKind.ParallelSram or ChipKind.ParallelFram or ChipKind.ParallelMram;

    /// <summary>Finds a size, page or address that the driver could not use, or returns null. A size of 0 means not given.</summary>
    public static (string Field, string Message)? FindLayoutProblem(ChipSpec chip, byte? address)
    {
        ArgumentNullException.ThrowIfNull(chip);
        int size = chip.SizeBytes;
        bool isI2c = chip.Kind is ChipKind.I2c or ChipKind.I2cSram or ChipKind.I2cFram or ChipKind.I2cEeprom;
        bool isParallel = chip.Kind is ChipKind.ParallelSram or ChipKind.ParallelFram or ChipKind.ParallelMram;
        if (isI2c && (size > 0x1_0000 || (size > 0x100 && !BitOperations.IsPow2(size))))
            return ("sizeBytes", "I2C memories up to 65536 bytes are supported, in powers of two.");
        if (chip.Kind is ChipKind.I2cFram or ChipKind.I2cEeprom && size is > 0x100 and <= 0x800 && (address & ((size >> 8) - 1)) != 0)
            return ("address", $"A {size}-byte part answers at several addresses. Give the lowest one.");

        // 512-byte SPI parts put an address bit in the command byte, which is not supported.
        if (size < 0 || (!isI2c && !isParallel && size is (> 0x100_0000 or (> 0x100 and <= 0x200))))
            return ("sizeBytes", "Use the size in bytes, up to 16777216. 512-byte SPI parts are not supported.");
        return chip.PageBytes is < 1 or > 256 || !BitOperations.IsPow2(chip.PageBytes)
            ? ("pageBytes", "The write page must be a power of two from 1 to 256.")
            : null;
    }

    /// <summary>Reads <paramref name="length"/> bytes.</summary>
    public async ValueTask<Result<byte[], JtagError>> ReadAsync(uint address, int length, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("device.memory.read");
        return CheckRange(address, length).TryGetError(out JtagError? rangeError)
            ? rangeError
            : await ReadRawAsync(address, length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes and verifies <paramref name="data"/>. The wiring is checked first, so a faulty bus writes nothing.</summary>
    public async ValueTask<Result<MemoryWriteReport, JtagError>> WriteAndVerifyAsync(uint address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("device.memory.write");
        if (CheckRange(address, data.Length).TryGetError(out JtagError? rangeError))
            return rangeError;
        if ((await CheckWiringAsync(cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wiringError))
            return wiringError;
        if ((await WriteRawAsync(address, data, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? writeError))
            return writeError;
        if ((await VerifyAsync(address, data, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? verifyError))
            return verifyError;
        return new MemoryWriteReport(Chip.Name, address, data.Length, Verified: true);
    }

    /// <summary>
    /// Writes a pattern and its complement over a small area (and, on parallel memories, one word per address line), checks
    /// each, then restores and verifies the original contents. Once writing has started it is not cancelled, so the original
    /// contents always get put back.
    /// </summary>
    public async ValueTask<Result<MemoryTestReport, JtagError>> TestAsync(uint address, int length, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("device.memory.test");
        if (length > MaxTestBytes)
            return new JtagError.Validation("length", $"A memory test covers 1 to {MaxTestBytes} bytes.");
        if (CheckRange(address, length).TryGetError(out JtagError? rangeError))
            return rangeError;
        if ((await CheckWiringAsync(cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wiringError))
            return wiringError;

        // Every area is written before any is checked, so two addresses that reach the same cell are caught.
        var areas = new List<(uint Address, int Length)>();
        foreach (uint probe in AddressProbes)
        {
            if (probe < address || probe >= address + (uint)length)
                areas.Add((probe, WordBytes));
        }

        areas.Add((address, length));
        var original = new List<(uint Address, byte[] Data)>();
        foreach ((uint at, int count) in areas)
        {
            if (!(await ReadRawAsync(at, count, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte[]? data, out JtagError? readError))
                return readError;
            original.Add((at, data));
        }

        if (await VerifyAllAsync(original, cancellationToken).ConfigureAwait(false) is { } unstable)
            return new JtagError.DeviceMismatch("two identical reads", "different data", $"Two reads of the same area differ, so nothing was written. {unstable.Message}");
        if (cancellationToken.IsCancellationRequested)
            return new JtagError.Cancelled("The memory test was cancelled before anything was written.");

        int index = 0;
        List<(uint, byte[])> pattern = [.. original.Select(a => (a.Address, a.Data.Select(_ => (byte)((index++ * 73) ^ 0xA5)).ToArray()))];
        List<(uint, byte[])> complement = [.. pattern.Select(a => (a.Item1, a.Item2.Select(b => (byte)~b).ToArray()))];
        JtagError? problem = await WriteThenVerifyAsync(pattern).ConfigureAwait(false) ?? await WriteThenVerifyAsync(complement).ConfigureAwait(false);
        if (await WriteThenVerifyAsync(original).ConfigureAwait(false) is { } restoreProblem)
        {
            string saved = string.Join(", ", original.Select(a => $"0x{a.Address:X}: {Convert.ToHexString(a.Data)}"));
            return new JtagError.OutcomeUnknown(
                Recovery("memory.test", $"The original contents were {saved}. Write them back once the bus is fixed."),
                $"The original contents of '{Chip.Name}' could not be restored: {restoreProblem.Message}");
        }

        return problem switch
        {
            null => new MemoryTestReport(Chip.Name, address, index, Math.Max(0, AddressProbes.Count - 1), OriginalRestored: true),
            JtagError.DeviceMismatch m => m with { Message = m.Message + " The original contents were restored." },
            _ => problem,
        };
    }

    private async ValueTask<JtagError?> WriteThenVerifyAsync(List<(uint Address, byte[] Data)> areas)
    {
        foreach ((uint address, byte[] data) in areas)
        {
            if ((await WriteRawAsync(address, data, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? writeError))
                return writeError;
        }

        return await VerifyAllAsync(areas, CancellationToken.None).ConfigureAwait(false);
    }

    private async ValueTask<JtagError?> VerifyAllAsync(List<(uint Address, byte[] Data)> areas, CancellationToken ct)
    {
        foreach ((uint address, byte[] data) in areas)
        {
            if ((await VerifyAsync(address, data, ct).ConfigureAwait(false)).TryGetError(out JtagError? error))
                return error;
        }

        return null;
    }

    private Result<Unit, JtagError> CheckRange(uint address, int length)
    {
        if (Chip.Kind == ChipKind.SpiPsram)
        {
            return new JtagError.Validation("chip",
                $"'{Chip.Name}' is PSRAM, which loses data if it stays selected for more than a few microseconds. Boundary scan is far slower, so only its ID can be checked.");
        }

        if (!IsSupported(Chip.Kind))
            return new JtagError.Validation("chip", $"'{Chip.Name}' is not a RAM or EEPROM.");
        if (Chip.SizeBytes <= 0)
            return new JtagError.Validation("chip", $"Set sizeBytes for '{Chip.Name}' in the board file; it decides how addresses are sent.");
        if (length is < 1 or > MaxBytes)
            return new JtagError.Validation("length", $"Use 1 to {MaxBytes} bytes at a time.");
        if (address % WordBytes != 0 || length % WordBytes != 0)
            return new JtagError.Validation("address", $"'{Chip.Name}' is {WordBytes * 8} bits wide, so the address and length must be multiples of {WordBytes}.");
        return address + (long)length > Chip.SizeBytes
            ? new JtagError.Validation("address", $"0x{address:X} plus {length} bytes runs past the end of '{Chip.Name}' ({Chip.SizeBytes} bytes).")
            : Unit.Value;
    }

    private async ValueTask<Result<Unit, JtagError>> CheckWiringAsync(CancellationToken ct)
    {
        if (!(await CheckAsync(ct).ConfigureAwait(false)).TryGetValue(out ChipIntegrityResult? result, out JtagError? error))
            return error;

        // An SRAM may hold contents, or be in a mode, that a read cannot tell from a stuck line. Only writing settles it.
        return result.Outcome is ChipCheckOutcome.Pass or ChipCheckOutcome.Inconclusive
            ? Unit.Value
            : new JtagError.DeviceMismatch("a passing copper check", result.Outcome.ToString(), $"Nothing was written to '{Chip.Name}'. {result.Detail}");
    }

    private async ValueTask<Result<Unit, JtagError>> VerifyAsync(uint address, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (!(await ReadRawAsync(address, data.Length, ct).ConfigureAwait(false)).TryGetValue(out byte[]? actual, out JtagError? error))
            return error;
        for (int i = 0; i < actual.Length; i++)
        {
            byte expected = data.Span[i];
            if (actual[i] != expected)
            {
                return new JtagError.DeviceMismatch($"0x{expected:X2} at 0x{address + (uint)i:X}", $"0x{actual[i]:X2}",
                    $"'{Chip.Name}' read 0x{actual[i]:X2} at 0x{address + (uint)i:X} instead of 0x{expected:X2}. The area may be write protected, or a line is unreliable.");
            }
        }

        return Unit.Value;
    }

    /// <summary>The error to return when a write is cancelled before the byte at <paramref name="done"/>.</summary>
    private protected JtagError Stopped(int done, int total) => done == 0
        ? new JtagError.Cancelled("The write was cancelled before anything was written.")
        : new JtagError.OutcomeUnknown(Recovery("memory.write", $"{done} of {total} bytes were written. Read the area back before writing again."),
            $"Writing '{Chip.Name}' was cancelled after {done} of {total} bytes.");

    private protected JtagError StayedBusy() =>
        new JtagError.OutcomeUnknown(Recovery("memory.write", "Read the area back before writing again."), $"'{Chip.Name}' stayed busy after a write.");

    private static RecoveryReport Recovery(string operation, string guidance) =>
        new(operation, "pinned probe", SafeStateAttempted: false, SafeStateConfirmed: false, guidance);
}

/// <summary>
/// SPI SRAM, FRAM, MRAM or EEPROM (<c>0x03</c> read, <c>0x02</c> write).
/// <satisfies id="JF-DEV-005"/>
/// </summary>
/// <param name="bus">Bus.</param>
/// <param name="chip">Chip.</param>
public sealed class SpiMemory(ISpiBus bus, ChipSpec chip) : ChipMemory(chip)
{
    private const int MaxChunk = 256;
    private const int SramPageBytes = 32;

    private protected override ValueTask<Result<ChipIntegrityResult, JtagError>> CheckAsync(CancellationToken ct) => ChipIntegrityVerifier.VerifySpiAsync(bus, Chip, ct);

    private protected override async ValueTask<Result<byte[], JtagError>> ReadRawAsync(uint address, int length, CancellationToken ct)
    {
        if (!(await ReadSramModeAsync(ct).ConfigureAwait(false)).TryGetValue(out byte mode, out JtagError? modeError))
            return modeError;
        byte[] data = new byte[length];
        for (int done = 0; done < length;)
        {
            uint at = address + (uint)done;
            int count = Math.Min(length - done, Chunk(mode, at, writing: false));
            if (!(await bus.TransferAsync(Command(0x03, at), count, ct).ConfigureAwait(false)).TryGetValue(out byte[]? part, out JtagError? error))
                return error;
            part.CopyTo(data, done);
            done += count;
        }

        return data;
    }

    private protected override async ValueTask<Result<Unit, JtagError>> WriteRawAsync(uint address, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (!(await ReadSramModeAsync(ct).ConfigureAwait(false)).TryGetValue(out byte mode, out JtagError? modeError))
            return modeError;
        for (int done = 0; done < data.Length;)
        {
            if (ct.IsCancellationRequested)
                return Stopped(done, data.Length);
            uint at = address + (uint)done;
            int count = Math.Min(data.Length - done, Chunk(mode, at, writing: true));
            byte[] frame = [.. Command(0x02, at), .. data.Slice(done, count).Span];
            if (Chip.Kind != ChipKind.SpiSram && (await bus.TransferAsync(new byte[] { 0x06 }, 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? enableError))
                return enableError;
            if ((await bus.TransferAsync(frame, 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? writeError))
                return writeError;
            if (Chip.Kind == ChipKind.SpiEeprom && (await WaitReadyAsync().ConfigureAwait(false)).TryGetError(out JtagError? busyError))
                return busyError;
            done += count;
        }

        // Some parts leave writing enabled after a write.
        if (Chip.Kind != ChipKind.SpiSram && (await bus.TransferAsync(new byte[] { 0x04 }, 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? disableError))
            return disableError;
        return Unit.Value;
    }

    private async ValueTask<Result<Unit, JtagError>> WaitReadyAsync()
    {
        var deadline = new BusyDeadline(16, TimeSpan.FromSeconds(1));
        while (deadline.TryPoll())
        {
            if (!(await bus.TransferAsync(new byte[] { 0x05 }, 1, CancellationToken.None).ConfigureAwait(false)).TryGetValue(out byte[]? status, out JtagError? error))
                return error;
            if ((status[0] & 0x01) == 0)
                return Unit.Value;
        }

        return StayedBusy();
    }

    /// <summary>Reads how an SRAM splits transfers. The mode is respected rather than changed.</summary>
    private async ValueTask<Result<byte, JtagError>> ReadSramModeAsync(CancellationToken ct)
    {
        if (Chip.Kind != ChipKind.SpiSram)
            return (byte)0;
        return (await bus.TransferAsync(new byte[] { 0x05 }, 1, ct).ConfigureAwait(false)).TryGetValue(out byte[]? mode, out JtagError? error)
            ? (byte)(mode[0] & 0xC0)
            : error;
    }

    private int Chunk(byte sramMode, uint address, bool writing) => Chip.Kind switch
    {
        ChipKind.SpiSram when sramMode == 0x80 => SramPageBytes - (int)(address % SramPageBytes),
        ChipKind.SpiSram when sramMode != 0x40 => 1,
        ChipKind.SpiEeprom when writing => Chip.PageBytes - (int)(address % (uint)Chip.PageBytes),
        _ => MaxChunk,
    };

    private byte[] Command(byte opcode, uint address) => Chip.SizeBytes switch
    {
        > 0x1_0000 => [opcode, (byte)(address >> 16), (byte)(address >> 8), (byte)address],
        > 0x100 => [opcode, (byte)(address >> 8), (byte)address],
        _ => [opcode, (byte)address],
    };
}

/// <summary>
/// I2C SRAM, FRAM or EEPROM. FRAM and EEPROM of 512 to 2048 bytes take one address byte and put the higher address bits in the
/// device address; larger parts, and SRAM above 256 bytes, take two address bytes.
/// <satisfies id="JF-DEV-005"/>
/// </summary>
/// <param name="bus">Bus.</param>
/// <param name="deviceAddress">7-bit device address.</param>
/// <param name="chip">Chip.</param>
public sealed class I2cMemory(II2cBus bus, byte deviceAddress, ChipSpec chip) : ChipMemory(chip)
{
    private const int MaxChunk = 64;

    private bool OneAddressByte => Chip.SizeBytes <= (Chip.Kind == ChipKind.I2cSram ? 0x100 : 0x800);

    private protected override ValueTask<Result<ChipIntegrityResult, JtagError>> CheckAsync(CancellationToken ct) =>
        ChipIntegrityVerifier.VerifyI2cAsync(bus, deviceAddress, Chip, ct);

    private (byte Device, byte[] Address) Locate(uint address) => OneAddressByte
        ? ((byte)(deviceAddress | (address >> 8)), [(byte)address])
        : (deviceAddress, [(byte)(address >> 8), (byte)address]);

    /// <summary>Bytes up to the next 256-byte boundary, where the device address may change.</summary>
    private static int ToBoundary(uint address) => 0x100 - (int)(address & 0xFF);

    private protected override async ValueTask<Result<byte[], JtagError>> ReadRawAsync(uint address, int length, CancellationToken ct)
    {
        byte[] data = new byte[length];
        for (int done = 0; done < length;)
        {
            uint at = address + (uint)done;
            int count = Math.Min(length - done, Math.Min(MaxChunk, ToBoundary(at)));
            (byte device, byte[] location) = Locate(at);
            if (!(await bus.WriteReadAsync(device, location, count, ct).ConfigureAwait(false)).TryGetValue(out byte[]? part, out JtagError? error))
                return error;
            part.CopyTo(data, done);
            done += count;
        }

        return data;
    }

    private protected override async ValueTask<Result<Unit, JtagError>> WriteRawAsync(uint address, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        for (int done = 0; done < data.Length;)
        {
            if (ct.IsCancellationRequested)
                return Stopped(done, data.Length);
            uint at = address + (uint)done;
            int limit = Chip.Kind == ChipKind.I2cEeprom ? Chip.PageBytes - (int)(at % (uint)Chip.PageBytes) : Math.Min(MaxChunk, ToBoundary(at));
            int count = Math.Min(data.Length - done, limit);
            (byte device, byte[] location) = Locate(at);
            if ((await bus.WriteReadAsync(device, (byte[])[.. location, .. data.Slice(done, count).Span], 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? writeError))
                return writeError;

            // An EEPROM does not acknowledge its address until the write has finished.
            if (Chip.Kind == ChipKind.I2cEeprom && (await WaitReadyAsync(device).ConfigureAwait(false)).TryGetError(out JtagError? busyError))
                return busyError;
            done += count;
        }

        return Unit.Value;
    }

    private async ValueTask<Result<Unit, JtagError>> WaitReadyAsync(byte device)
    {
        var deadline = new BusyDeadline(16, TimeSpan.FromSeconds(1));
        while (deadline.TryPoll())
        {
            if (!(await bus.ProbeAddressAsync(device, CancellationToken.None).ConfigureAwait(false)).TryGetValue(out bool ready, out JtagError? error))
                return error;
            if (ready)
                return Unit.Value;
        }

        return StayedBusy();
    }
}

/// <summary>
/// Asynchronous parallel SRAM, FRAM or MRAM, 8 or 16 bits wide. On 16-bit parts D0 to D7 hold the even byte.
/// <satisfies id="JF-DEV-005"/>
/// </summary>
/// <param name="bus">Bus.</param>
/// <param name="chip">Chip.</param>
public sealed class ParallelMemory(IParallelBus bus, ChipSpec chip) : ChipMemory(chip)
{
    private const int MaxWordsPerBatch = 512;

    private protected override int WordBytes => bus.DataBits / 8;

    private protected override IReadOnlyList<uint> AddressProbes =>
        [0, .. Enumerable.Range(0, bus.AddressBits).Select(i => (1u << i) * (uint)WordBytes)];

    private protected override ValueTask<Result<ChipIntegrityResult, JtagError>> CheckAsync(CancellationToken ct) =>
        ChipIntegrityVerifier.VerifyParallelAsync(bus, Chip, ct);

    private protected override async ValueTask<Result<byte[], JtagError>> ReadRawAsync(uint address, int length, CancellationToken ct)
    {
        byte[] data = new byte[length];
        foreach (int[] batch in Enumerable.Range(0, length / WordBytes).Chunk(MaxWordsPerBatch))
        {
            if (!(await bus.ReadAsync([.. batch.Select(i => (address / (uint)WordBytes) + (uint)i)], ct).ConfigureAwait(false)).TryGetValue(out uint[]? words, out JtagError? error))
                return error;
            for (int i = 0; i < words.Length; i++)
            {
                for (int b = 0; b < WordBytes; b++)
                    data[(batch[i] * WordBytes) + b] = (byte)(words[i] >> (8 * b));
            }
        }

        return data;
    }

    private protected override async ValueTask<Result<Unit, JtagError>> WriteRawAsync(uint address, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        foreach (int[] batch in Enumerable.Range(0, data.Length / WordBytes).Chunk(MaxWordsPerBatch))
        {
            if (ct.IsCancellationRequested)
                return Stopped(batch[0] * WordBytes, data.Length);
            ParallelWord[] words = [.. batch.Select(i => new ParallelWord(
                (address / (uint)WordBytes) + (uint)i,
                WordBytes == 1 ? data.Span[i] : (uint)(data.Span[i * 2] | (data.Span[(i * 2) + 1] << 8))))];
            if ((await bus.WriteAsync(words, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? error))
                return error;
        }

        return Unit.Value;
    }
}
