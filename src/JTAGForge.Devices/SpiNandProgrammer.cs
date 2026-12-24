using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>Result of a SPI NAND page program and verify operation.</summary>
/// <param name="PageAddress">24-bit page address programmed.</param>
/// <param name="ColumnAddress">16-bit byte offset within the page.</param>
/// <param name="BytesProgrammed">Number of bytes written and verified.</param>
/// <param name="BlockErased">True when a block erase (<c>0xD8</c>) was executed first.</param>
/// <param name="Verified">True when readback matched byte-for-byte.</param>
/// <param name="Unlocked">True when block protection was found and cleared first. It stays cleared until power-off.</param>
public sealed record class SpiNandProgramReport(
    uint PageAddress,
    ushort ColumnAddress,
    int BytesProgrammed,
    bool BlockErased,
    bool Verified,
    bool Unlocked = false);

/// <summary>
/// SPI NAND flash page reader and programmer (<c>0x13</c> Page Read, <c>0x03</c> Read Cache, <c>0x06</c> WREN,
/// <c>0xD8</c> Block Erase, <c>0x02</c> Program Load, <c>0x10</c> Program Execute, <c>0x0F 0xC0</c> OIP polling).
/// <satisfies id="JF-DEV-001"/>
/// <satisfies id="JF-DEV-002"/>
/// <satisfies id="JF-DEV-006"/>
/// </summary>
public static class SpiNandProgrammer
{
    private const int PageBytes = 2048;
    private const int PagesPerBlock = 64;
    private const byte ProtectionFeature = 0xA0;
    private const byte StatusFeature = 0xC0;
    private const byte BlockProtectBits = 0x78;
    private const byte Busy = 0x01;
    private const byte EraseFailed = 0x04;
    private const byte ProgramFailed = 0x08;
    private const int MinOipPolls = 64;
    private static readonly TimeSpan BusyTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>Reads <paramref name="length"/> bytes from <paramref name="pageAddress"/> at <paramref name="columnAddress"/>.</summary>
    public static async ValueTask<Result<byte[], JtagError>> ReadPageAsync(
        ISpiBus bus, uint pageAddress, ushort columnAddress, int length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        if (length is < 1 or > PageBytes || columnAddress + length > PageBytes)
            return new JtagError.Validation("length", $"SPI NAND page read must stay within 0..{PageBytes}.");

        using var stage = Log.Stage("device.spinand.read");
        return await ReadRawAsync(bus, pageAddress, columnAddress, length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Optionally erases the block, programs part of one page and verifies the readback. Before changing anything it refuses a
    /// write-protected part, unless <paramref name="unlock"/> is set, and a block marked bad, unless <paramref name="ignoreBadBlocks"/>
    /// is set. Assumes 64 pages per block. An unlocked part stays unlocked until it is powered off or protected again.
    /// </summary>
    public static async ValueTask<Result<SpiNandProgramReport, JtagError>> ProgramPageAndVerifyAsync(
        ISpiBus bus,
        uint pageAddress,
        ushort columnAddress,
        ReadOnlyMemory<byte> data,
        bool eraseBlock = true,
        bool unlock = false,
        bool ignoreBadBlocks = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bus);
        if (data.Length is < 1 or > PageBytes || columnAddress + data.Length > PageBytes)
            return new JtagError.Validation("data", $"SPI NAND page write must stay within 0..{PageBytes}.");
        if (pageAddress > 0xFF_FFFF)
            return new JtagError.Validation("page", "SPI NAND page addresses have 24 bits.");

        using var stage = Log.Stage("device.spinand.program");

        if ((await WaitReadyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? idleErr))
            return idleErr;
        if (!(await GetFeatureAsync(bus, ProtectionFeature, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte protection, out JtagError? protErr))
            return protErr;
        bool isProtected = (protection & BlockProtectBits) != 0;
        if (isProtected && !unlock)
        {
            return new JtagError.Validation("unlock",
                $"The SPI NAND is write protected (protection register {protection:X2}), so nothing was changed. "
                + "Many parts power up this way. Repeat with unlock (--unlock on the command line) to clear the protection.");
        }

        if (!ignoreBadBlocks)
        {
            uint firstPage = pageAddress - (pageAddress % PagesPerBlock);
            if (!(await ReadRawAsync(bus, firstPage, PageBytes, 1, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte[]? marker, out JtagError? markerErr))
                return markerErr;
            if (marker[0] != 0xFF)
            {
                uint block = pageAddress / PagesPerBlock;
                return new JtagError.DeviceMismatch($"0xFF bad-block marker in block {block}", $"0x{marker[0]:X2}",
                    $"Block {block} is marked bad (page {firstPage}, first spare byte), so nothing was erased or written. "
                    + "If that byte is ordinary data from an earlier raw image, repeat with bad-block checking off.");
            }
        }

        // From here on the part changes, so the sequence is always carried through instead of being cancelled halfway.
        if (cancellationToken.IsCancellationRequested)
            return new JtagError.Cancelled("Cancelled before programming; nothing was changed.");
        if (isProtected && (await UnlockAsync(bus, protection).ConfigureAwait(false)).TryGetError(out JtagError? unlockErr))
            return unlockErr;

        byte[] row = [(byte)(pageAddress >> 16), (byte)(pageAddress >> 8), (byte)pageAddress];
        if (eraseBlock)
        {
            if ((await WriteEnableAsync(bus).ConfigureAwait(false)).TryGetError(out JtagError? wrenErr))
                return wrenErr;
            if ((await bus.TransferAsync((byte[])[0xD8, .. row], 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? beErr))
                return beErr;
            if ((await FinishWriteAsync(bus, "erase", $"block {pageAddress / PagesPerBlock}", EraseFailed).ConfigureAwait(false)).TryGetError(out JtagError? eraseErr))
                return eraseErr;
        }

        if ((await WriteEnableAsync(bus).ConfigureAwait(false)).TryGetError(out JtagError? wren2Err))
            return wren2Err;
        byte[] loadCmd = [0x02, (byte)(columnAddress >> 8), (byte)columnAddress, .. data.Span];
        if ((await bus.TransferAsync(loadCmd, 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? loadErr))
            return loadErr;
        if ((await bus.TransferAsync((byte[])[0x10, .. row], 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? execErr))
            return execErr;
        if ((await FinishWriteAsync(bus, "program", $"page {pageAddress}", ProgramFailed).ConfigureAwait(false)).TryGetError(out JtagError? programErr))
            return programErr;

        Result<byte[], JtagError> readback = await ReadRawAsync(bus, pageAddress, columnAddress, data.Length, CancellationToken.None).ConfigureAwait(false);
        if (!readback.TryGetValue(out byte[]? actual, out JtagError? readErr))
            return readErr;

        ReadOnlySpan<byte> expected = data.Span;
        for (int i = 0; i < expected.Length; i++)
        {
            if (actual[i] != expected[i])
            {
                return new JtagError.DeviceMismatch(
                    $"0x{expected[i]:X2} at page 0x{pageAddress:X} col {columnAddress + i}",
                    $"0x{actual[i]:X2}",
                    $"SPI NAND readback verification failed at offset {i}: expected 0x{expected[i]:X2}, read 0x{actual[i]:X2}.");
            }
        }

        return new SpiNandProgramReport(pageAddress, columnAddress, data.Length, eraseBlock, Verified: true, Unlocked: isProtected);
    }

    private static async ValueTask<Result<byte[], JtagError>> ReadRawAsync(
        ISpiBus bus, uint pageAddress, int columnAddress, int length, CancellationToken ct)
    {
        byte[] pageRead = [0x13, (byte)(pageAddress >> 16), (byte)(pageAddress >> 8), (byte)pageAddress];
        if ((await bus.TransferAsync(pageRead, 0, ct).ConfigureAwait(false)).TryGetError(out JtagError? prErr))
            return prErr;
        if ((await WaitReadyAsync(bus, ct).ConfigureAwait(false)).TryGetError(out JtagError? oipErr))
            return oipErr;
        byte[] readCache = [0x03, (byte)(columnAddress >> 8), (byte)columnAddress, 0x00];
        return await bus.TransferAsync(readCache, length, ct).ConfigureAwait(false);
    }

    private static async ValueTask<Result<Unit, JtagError>> UnlockAsync(ISpiBus bus, byte protection)
    {
        // Only the block-protect bits: the others select unrelated behavior such as the use of the WP# pin.
        byte[] setFeature = [0x1F, ProtectionFeature, (byte)(protection & ~BlockProtectBits)];
        if ((await bus.TransferAsync(setFeature, 0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? setErr))
            return setErr;
        if (!(await GetFeatureAsync(bus, ProtectionFeature, CancellationToken.None).ConfigureAwait(false)).TryGetValue(out byte after, out JtagError? readErr))
            return readErr;
        return (after & BlockProtectBits) == 0
            ? Unit.Value
            : new JtagError.DeviceMismatch("block-protect bits clear", $"{after:X2}",
                "The SPI NAND stayed write protected after the unlock, so no data was changed. Its WP# pin may be low, or its protection locked until power-off.");
    }

    private static async ValueTask<Result<byte, JtagError>> GetFeatureAsync(ISpiBus bus, byte register, CancellationToken ct) =>
        (await bus.TransferAsync((byte[])[0x0F, register], 1, ct).ConfigureAwait(false)).Map(rx => rx[0]);

    private static async ValueTask<Result<Unit, JtagError>> WriteEnableAsync(ISpiBus bus)
    {
        Result<byte[], JtagError> res = await bus.TransferAsync(new byte[] { 0x06 }, 0, CancellationToken.None).ConfigureAwait(false);
        return res.TryGetError(out JtagError? err) ? err : Unit.Value;
    }

    /// <summary>Waits until the part is idle and returns its status, or null when it is still busy at the time limit.</summary>
    private static async ValueTask<Result<byte?, JtagError>> PollAsync(ISpiBus bus, CancellationToken ct)
    {
        var deadline = new BusyDeadline(MinOipPolls, BusyTimeout);
        while (deadline.TryPoll())
        {
            if (!(await GetFeatureAsync(bus, StatusFeature, ct).ConfigureAwait(false)).TryGetValue(out byte status, out JtagError? err))
                return err;
            if ((status & Busy) == 0)
                return (byte?)status;
        }

        return (byte?)null;
    }

    private static async ValueTask<Result<Unit, JtagError>> WaitReadyAsync(ISpiBus bus, CancellationToken ct)
    {
        if (!(await PollAsync(bus, ct).ConfigureAwait(false)).TryGetValue(out byte? status, out JtagError? error))
            return error;
        return status is not null
            ? Unit.Value
            : new JtagError.DeviceMismatch("OIP=0", "OIP=1", "The SPI NAND stayed busy (OIP=1), or MISO is stuck high.");
    }

    private static async ValueTask<Result<Unit, JtagError>> FinishWriteAsync(ISpiBus bus, string operation, string where, byte failBit)
    {
        if (!(await PollAsync(bus, CancellationToken.None).ConfigureAwait(false)).TryGetValue(out byte? status, out JtagError? error))
            return error;
        if (status is not byte done)
        {
            return new JtagError.OutcomeUnknown(
                new RecoveryReport("flash.program_nand", "nand", SafeStateAttempted: false, SafeStateConfirmed: false,
                    Guidance: "Do not replay automatically: read the affected block back and reconcile before retrying."),
                $"The SPI NAND stayed busy past the time limit during {operation} of {where}.");
        }

        return (done & failBit) == 0
            ? Unit.Value
            : new JtagError.DeviceMismatch("fail flag clear", $"{done:X2}",
                $"The SPI NAND reported that {operation} of {where} failed: the block is worn out, bad or protected.");
    }
}
