using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>Result of a SPI NOR erase/program/verify operation.</summary>
/// <param name="Address">Starting 24-bit byte address.</param>
/// <param name="BytesProgrammed">Total number of bytes written and verified.</param>
/// <param name="SectorsErased">Number of 4 KiB sectors erased prior to programming.</param>
/// <param name="PagesProgrammed">Number of 256-byte page-program operations issued.</param>
/// <param name="Verified">True when byte-for-byte readback matched.</param>
public sealed record class SpiNorProgramReport(
    uint Address,
    int BytesProgrammed,
    int SectorsErased,
    int PagesProgrammed,
    bool Verified);

/// <summary>
/// JEDEC SPI NOR flash reader and programmer (<c>0x03</c> Read, <c>0x06</c> WREN, <c>0x20</c> 4 KiB Sector Erase,
/// <c>0x02</c> 256-byte Page Program, <c>0x05</c> WIP polling, and byte-for-byte readback verification).
/// <satisfies id="JF-DEV-001"/>
/// <satisfies id="JF-DEV-002"/>
/// </summary>
public static class SpiNorProgrammer
{
    private const int MaxTransferBytes = 65536;
    private const int SectorSize = 4096;
    private const int PageSize = 256;
    private const int MinWipPolls = 64;
    private static readonly TimeSpan BusyTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Reads <paramref name="length"/> bytes starting at 24-bit <paramref name="address"/> using <c>0x03</c>.</summary>
    public static async ValueTask<Result<byte[], JtagError>> ReadAsync(
        ISpiBus bus, uint address, int length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        if (length is < 1 or > MaxTransferBytes)
            return new JtagError.Validation("length", $"Read length must be in 1..{MaxTransferBytes}.");
        if (address + (uint)length > 0x0100_0000u)
            return new JtagError.Validation("address", "Read range exceeds 24-bit SPI NOR address space.");

        using var stage = Log.Stage("device.spinor.read");
        byte[] cmd = [0x03, (byte)(address >> 16), (byte)(address >> 8), (byte)address];
        return await bus.TransferAsync(cmd, length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Erases touched 4 KiB sectors (when <paramref name="eraseSectors"/> is true), programs <paramref name="data"/>
    /// across 256-byte page boundaries, polls WIP (<c>0x05</c>), and verifies byte-for-byte via <c>0x03</c>.
    /// </summary>
    public static async ValueTask<Result<SpiNorProgramReport, JtagError>> ProgramAndVerifyAsync(
        ISpiBus bus,
        uint address,
        ReadOnlyMemory<byte> data,
        bool eraseSectors = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bus);
        if (data.Length is < 1 or > MaxTransferBytes)
            return new JtagError.Validation("data", $"Program payload must be 1..{MaxTransferBytes} bytes.");
        if (address + (uint)data.Length > 0x0100_0000u)
            return new JtagError.Validation("address", "Program range exceeds 24-bit SPI NOR address space.");

        using var stage = Log.Stage("device.spinor.program");

        int sectorsErased = 0;
        if (eraseSectors)
        {
            uint firstSector = address & ~(uint)(SectorSize - 1);
            uint lastSector = (address + (uint)data.Length - 1u) & ~(uint)(SectorSize - 1);
            for (uint sec = firstSector; sec <= lastSector; sec += SectorSize)
            {
                if ((await WriteEnableAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wrenErr))
                    return wrenErr;
                byte[] seCmd = [0x20, (byte)(sec >> 16), (byte)(sec >> 8), (byte)sec];
                if ((await bus.TransferAsync(seCmd, 0, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? seErr))
                    return seErr;
                if ((await WaitReadyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wipErr))
                    return wipErr;
                sectorsErased++;
            }
        }

        int pagesProgrammed = 0;
        int offset = 0;
        while (offset < data.Length)
        {
            uint curAddr = address + (uint)offset;
            int pageRemain = PageSize - (int)(curAddr & (PageSize - 1));
            int chunk = Math.Min(pageRemain, data.Length - offset);

            if ((await WriteEnableAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wrenErr))
                return wrenErr;

            byte[] pp = new byte[4 + chunk];
            pp[0] = 0x02;
            pp[1] = (byte)(curAddr >> 16);
            pp[2] = (byte)(curAddr >> 8);
            pp[3] = (byte)curAddr;
            data.Span.Slice(offset, chunk).CopyTo(pp.AsSpan(4));

            if ((await bus.TransferAsync(pp, 0, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? ppErr))
                return ppErr;
            if ((await WaitReadyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? wipErr))
                return wipErr;

            pagesProgrammed++;
            offset += chunk;
        }

        Result<byte[], JtagError> readback = await ReadAsync(bus, address, data.Length, cancellationToken).ConfigureAwait(false);
        if (!readback.TryGetValue(out byte[]? actual, out JtagError? readErr))
            return readErr;

        ReadOnlySpan<byte> expected = data.Span;
        for (int i = 0; i < expected.Length; i++)
        {
            if (actual[i] != expected[i])
            {
                return new JtagError.DeviceMismatch(
                    $"0x{expected[i]:X2} at 0x{address + (uint)i:X6}",
                    $"0x{actual[i]:X2}",
                    $"SPI NOR readback verification failed at offset {i} (address 0x{address + (uint)i:X6}): expected 0x{expected[i]:X2}, read 0x{actual[i]:X2}.");
            }
        }

        return new SpiNorProgramReport(address, data.Length, sectorsErased, pagesProgrammed, Verified: true);
    }

    private static async ValueTask<Result<Unit, JtagError>> WriteEnableAsync(ISpiBus bus, CancellationToken ct)
    {
        Result<byte[], JtagError> res = await bus.TransferAsync(new byte[] { 0x06 }, 0, ct).ConfigureAwait(false);
        return res.TryGetError(out JtagError? err) ? err : Unit.Value;
    }

    private static async ValueTask<Result<Unit, JtagError>> WaitReadyAsync(ISpiBus bus, CancellationToken ct)
    {
        var deadline = new BusyDeadline(MinWipPolls, BusyTimeout);
        while (deadline.TryPoll())
        {
            Result<byte[], JtagError> res = await bus.TransferAsync(new byte[] { 0x05 }, 1, ct).ConfigureAwait(false);
            if (!res.TryGetValue(out byte[]? sr, out JtagError? err))
                return err;
            if ((sr[0] & 0x01) == 0)
                return Unit.Value;
        }

        return new JtagError.DeviceMismatch("WIP=0", "WIP=1", "SPI NOR stayed busy (WIP=1) past the erase/program time limit.");
    }
}
