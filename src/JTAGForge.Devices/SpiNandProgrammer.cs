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
public sealed record class SpiNandProgramReport(
    uint PageAddress,
    ushort ColumnAddress,
    int BytesProgrammed,
    bool BlockErased,
    bool Verified);

/// <summary>
/// SPI NAND flash page reader and programmer (<c>0x13</c> Page Read, <c>0x03</c> Read Cache, <c>0x06</c> WREN,
/// <c>0xD8</c> Block Erase, <c>0x02</c> Program Load, <c>0x10</c> Program Execute, <c>0x0F 0xC0</c> OIP polling).
/// <satisfies id="JF-DEV-001"/>
/// <satisfies id="JF-DEV-002"/>
/// </summary>
public static class SpiNandProgrammer
{
    private const int PageBytes = 2048;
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
        byte[] pageRead = [0x13, (byte)(pageAddress >> 16), (byte)(pageAddress >> 8), (byte)pageAddress];
        if ((await bus.TransferAsync(pageRead, 0, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? prErr))
            return prErr;
        if ((await WaitReadyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? oipErr))
            return oipErr;

        byte[] readCache = [0x03, (byte)(columnAddress >> 8), (byte)columnAddress, 0x00];
        return await bus.TransferAsync(readCache, length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Optionally erases the block, loads cache, executes program, polls OIP, and verifies readback.</summary>
    public static async ValueTask<Result<SpiNandProgramReport, JtagError>> ProgramPageAndVerifyAsync(
        ISpiBus bus,
        uint pageAddress,
        ushort columnAddress,
        ReadOnlyMemory<byte> data,
        bool eraseBlock = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bus);
        if (data.Length is < 1 or > PageBytes || columnAddress + data.Length > PageBytes)
            return new JtagError.Validation("data", $"SPI NAND page write must stay within 0..{PageBytes}.");

        using var stage = Log.Stage("device.spinand.program");

        if (eraseBlock)
        {
            if ((await WriteEnableAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wrenErr))
                return wrenErr;
            byte[] eraseCmd = [0xD8, (byte)(pageAddress >> 16), (byte)(pageAddress >> 8), (byte)pageAddress];
            if ((await bus.TransferAsync(eraseCmd, 0, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? beErr))
                return beErr;
            if ((await WaitReadyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? oipErr))
                return oipErr;
        }

        if ((await WriteEnableAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wren2Err))
            return wren2Err;

        byte[] loadCmd = new byte[3 + data.Length];
        loadCmd[0] = 0x02;
        loadCmd[1] = (byte)(columnAddress >> 8);
        loadCmd[2] = (byte)columnAddress;
        data.Span.CopyTo(loadCmd.AsSpan(3));
        if ((await bus.TransferAsync(loadCmd, 0, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? loadErr))
            return loadErr;

        byte[] execCmd = [0x10, (byte)(pageAddress >> 16), (byte)(pageAddress >> 8), (byte)pageAddress];
        if ((await bus.TransferAsync(execCmd, 0, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? execErr))
            return execErr;
        if ((await WaitReadyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? oip2Err))
            return oip2Err;

        Result<byte[], JtagError> readback = await ReadPageAsync(bus, pageAddress, columnAddress, data.Length, cancellationToken).ConfigureAwait(false);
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

        return new SpiNandProgramReport(pageAddress, columnAddress, data.Length, eraseBlock, Verified: true);
    }

    private static async ValueTask<Result<Unit, JtagError>> WriteEnableAsync(ISpiBus bus, CancellationToken ct)
    {
        Result<byte[], JtagError> res = await bus.TransferAsync(new byte[] { 0x06 }, 0, ct).ConfigureAwait(false);
        return res.TryGetError(out JtagError? err) ? err : Unit.Value;
    }

    private static async ValueTask<Result<Unit, JtagError>> WaitReadyAsync(ISpiBus bus, CancellationToken ct)
    {
        var deadline = new BusyDeadline(MinOipPolls, BusyTimeout);
        while (deadline.TryPoll())
        {
            Result<byte[], JtagError> res = await bus.TransferAsync(new byte[] { 0x0F, 0xC0 }, 1, ct).ConfigureAwait(false);
            if (!res.TryGetValue(out byte[]? sr, out JtagError? err))
                return err;
            if ((sr[0] & 0x01) == 0)
                return Unit.Value;
        }

        return new JtagError.DeviceMismatch("OIP=0", "OIP=1", "SPI NAND stayed busy (OIP=1) past the erase/program time limit.");
    }
}
