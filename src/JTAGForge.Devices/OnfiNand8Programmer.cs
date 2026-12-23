using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>Array organisation read from a CRC-checked ONFI parameter page.</summary>
/// <param name="Manufacturer">Manufacturer text.</param>
/// <param name="Model">Device model text.</param>
/// <param name="PageBytes">Data bytes per page, excluding spare.</param>
/// <param name="SpareBytes">Spare (out-of-band) bytes per page.</param>
/// <param name="PagesPerBlock">Pages per erase block.</param>
/// <param name="BlocksPerLun">Blocks per logical unit.</param>
/// <param name="Luns">Logical units.</param>
/// <param name="ColumnCycles">Column address cycles.</param>
/// <param name="RowCycles">Row address cycles.</param>
/// <param name="EccBitsRequired">Bits of ECC the part needs per 512 bytes, or null when it defers to the extended parameter page.</param>
public sealed record class OnfiNandGeometry(
    string Manufacturer,
    string Model,
    int PageBytes,
    int SpareBytes,
    int PagesPerBlock,
    int BlocksPerLun,
    int Luns,
    int ColumnCycles,
    int RowCycles,
    int? EccBitsRequired)
{
    /// <summary>Blocks in the whole device.</summary>
    public long TotalBlocks => (long)BlocksPerLun * Luns;

    /// <summary>Pages in the whole device.</summary>
    public long TotalPages => TotalBlocks * PagesPerBlock;

    /// <summary>Builds column then row address cycles, low byte first.</summary>
    internal byte[] Address(long page, int column)
    {
        byte[] cycles = new byte[ColumnCycles + RowCycles];
        for (int i = 0; i < ColumnCycles; i++)
            cycles[i] = (byte)(column >> (8 * i));
        RowAddress(page).CopyTo(cycles, ColumnCycles);
        return cycles;
    }

    /// <summary>
    /// Builds the row address cycles for a linear page number. Page, block and LUN each occupy their own bit field, so parts
    /// whose counts are not powers of two leave gaps that a plain linear page number would get wrong.
    /// </summary>
    internal byte[] RowAddress(long page)
    {
        long block = page / PagesPerBlock;
        int pageBits = BitsFor(PagesPerBlock);
        long row = (page % PagesPerBlock)
            | ((block % BlocksPerLun) << pageBits)
            | ((block / BlocksPerLun) << (pageBits + BitsFor(BlocksPerLun)));
        byte[] cycles = new byte[RowCycles];
        for (int i = 0; i < RowCycles; i++)
            cycles[i] = (byte)(row >> (8 * i));
        return cycles;
    }

    private static int BitsFor(int count) => BitOperations.Log2((uint)count - 1u) + 1;
}

/// <summary>Bytes read from a parallel NAND.</summary>
/// <param name="Geometry">Array organisation.</param>
/// <param name="Page">First page read.</param>
/// <param name="Column">Byte offset within the first page.</param>
/// <param name="IncludesSpare">True when each page's spare bytes follow its data bytes.</param>
/// <param name="Data">Raw bytes; no ECC correction is applied.</param>
public sealed record class OnfiNandReadReport(OnfiNandGeometry Geometry, long Page, int Column, bool IncludesSpare, byte[] Data);

/// <summary>Result of erasing parallel NAND blocks.</summary>
/// <param name="Geometry">Array organisation.</param>
/// <param name="FirstBlock">First block erased.</param>
/// <param name="BlocksErased">Number of blocks erased.</param>
public sealed record class OnfiNandEraseReport(OnfiNandGeometry Geometry, long FirstBlock, int BlocksErased);

/// <summary>Result of programming and verifying parallel NAND pages.</summary>
/// <param name="Geometry">Array organisation.</param>
/// <param name="Page">First page programmed.</param>
/// <param name="Column">Byte offset within the first page.</param>
/// <param name="BytesProgrammed">Bytes written and verified.</param>
/// <param name="PagesProgrammed">Pages programmed.</param>
/// <param name="BlocksErased">Blocks erased first.</param>
/// <param name="OtherPagesErased">Pages in the erased blocks that this operation left blank; any earlier contents are gone.</param>
/// <param name="IncludesSpare">True when the data carried each page's spare bytes.</param>
/// <param name="Verified">True when readback matched byte-for-byte.</param>
public sealed record class OnfiNandProgramReport(
    OnfiNandGeometry Geometry,
    long Page,
    int Column,
    int BytesProgrammed,
    int PagesProgrammed,
    int BlocksErased,
    long OtherPagesErased,
    bool IncludesSpare,
    bool Verified);

/// <summary>
/// Raw reader, eraser and programmer for 8-bit parallel ONFI NAND (<c>00h/30h</c> Read, <c>60h/D0h</c> Block Erase,
/// <c>80h/10h</c> Page Program, <c>70h</c> Status). Geometry and address cycles come from the part's own parameter page, whose
/// CRC must be valid before anything is erased or written. No ECC is generated or applied.
/// <satisfies id="JF-DEV-001"/>
/// <satisfies id="JF-DEV-004"/>
/// </summary>
public static class OnfiNand8Programmer
{
    /// <summary>Largest single read or program.</summary>
    public const int MaxImageBytes = 64 << 20;

    private const int ParameterPageLength = 256;
    private const int ParameterPageCopies = 3;
    private const int BusChunk = 1 << 14;
    private const int MinBusyPolls = 64;
    private const byte StatusFail = 0x01;
    private const byte StatusReady = 0x40;
    private const byte StatusNotProtected = 0x80;
    private static readonly TimeSpan BusyTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>Resets the part and reads its geometry from the first parameter page copy with a valid CRC.</summary>
    public static ValueTask<Result<OnfiNandGeometry, JtagError>> ReadGeometryAsync(INand8Bus bus, CancellationToken cancellationToken) =>
        WithReleaseAsync(bus, () => IdentifyAsync(bus, cancellationToken));

    /// <summary>
    /// Reads <paramref name="length"/> raw bytes starting at a page and column, continuing into following pages. With
    /// <paramref name="includeSpare"/> each page contributes its data bytes followed by its spare bytes.
    /// </summary>
    public static ValueTask<Result<OnfiNandReadReport, JtagError>> ReadAsync(
        INand8Bus bus, long page, int column, int length, bool includeSpare, CancellationToken cancellationToken) =>
        WithReleaseAsync<OnfiNandReadReport>(bus, async () =>
        {
            using var stage = Log.Stage("device.onfi.read");
            if (!(await IdentifyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetValue(out OnfiNandGeometry? g, out JtagError? idError))
                return idError;
            if (CheckRange(g, page, column, length, includeSpare).TryGetError(out JtagError? rangeError))
                return rangeError;

            byte[] data = new byte[length];
            foreach (Span span in Pages(g, page, column, length, includeSpare))
            {
                if (!(await ReadPageAsync(bus, g, span.Page, span.Column, span.Length, cancellationToken).ConfigureAwait(false))
                    .TryGetValue(out byte[]? bytes, out JtagError? readError))
                    return readError;
                bytes.CopyTo(data, span.Offset);
            }

            return new OnfiNandReadReport(g, page, column, includeSpare, data);
        });

    /// <summary>
    /// Erases <paramref name="count"/> blocks. Every block's bad-block marker is checked before the first erase, because
    /// erasing a factory-marked bad block destroys the only record that it is bad.
    /// </summary>
    public static ValueTask<Result<OnfiNandEraseReport, JtagError>> EraseBlocksAsync(
        INand8Bus bus, long firstBlock, int count, bool ignoreBadBlocks, CancellationToken cancellationToken) =>
        WithReleaseAsync<OnfiNandEraseReport>(bus, async () =>
        {
            using var stage = Log.Stage("device.onfi.erase");
            if (!(await IdentifyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetValue(out OnfiNandGeometry? g, out JtagError? idError))
                return idError;
            if (count < 1 || firstBlock < 0 || firstBlock + count > g.TotalBlocks)
                return new JtagError.Validation("block", $"Blocks must stay within 0..{g.TotalBlocks - 1}.");
            if ((await EraseCheckedAsync(bus, g, firstBlock, count, ignoreBadBlocks, cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? eraseError))
                return eraseError;
            return new OnfiNandEraseReport(g, firstBlock, count);
        });

    /// <summary>
    /// Optionally erases every block the data touches, programs the pages in ascending order and verifies each page by
    /// readback. Blocks are used exactly as addressed: a bad block stops the operation before anything is erased.
    /// </summary>
    public static ValueTask<Result<OnfiNandProgramReport, JtagError>> ProgramAndVerifyAsync(
        INand8Bus bus,
        long page,
        int column,
        ReadOnlyMemory<byte> data,
        bool includeSpare,
        bool eraseBlocks,
        bool ignoreBadBlocks,
        CancellationToken cancellationToken) =>
        WithReleaseAsync<OnfiNandProgramReport>(bus, async () =>
        {
            using var stage = Log.Stage("device.onfi.program");
            if (!(await IdentifyAsync(bus, cancellationToken).ConfigureAwait(false)).TryGetValue(out OnfiNandGeometry? g, out JtagError? idError))
                return idError;
            if (CheckRange(g, page, column, data.Length, includeSpare).TryGetError(out JtagError? rangeError))
                return rangeError;

            List<Span> spans = [.. Pages(g, page, column, data.Length, includeSpare)];
            long firstBlock = page / g.PagesPerBlock;
            int blocks = (int)((spans[^1].Page / g.PagesPerBlock) - firstBlock + 1);

            Result<Unit, JtagError> prepared = eraseBlocks
                ? await EraseCheckedAsync(bus, g, firstBlock, blocks, ignoreBadBlocks, cancellationToken).ConfigureAwait(false)
                : await CheckWritableAsync(bus, g, firstBlock, blocks, ignoreBadBlocks, cancellationToken).ConfigureAwait(false);
            if (prepared.TryGetError(out JtagError? prepareError))
                return prepareError;

            bool changed = eraseBlocks;
            foreach (Span span in spans)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Stopped("flash.program_onfi_nand", $"before page {span.Page}", changed);

                ReadOnlyMemory<byte> chunk = data.Slice(span.Offset, span.Length);
                if ((await ProgramPageAsync(bus, g, span.Page, span.Column, chunk).ConfigureAwait(false)).TryGetError(out JtagError? programError))
                    return programError;
                changed = true;

                if (!(await ReadPageAsync(bus, g, span.Page, span.Column, span.Length, CancellationToken.None).ConfigureAwait(false))
                    .TryGetValue(out byte[]? actual, out JtagError? readError))
                    return readError;
                if (Compare(g, span, chunk.Span, actual) is { } mismatch)
                    return mismatch;
            }

            return new OnfiNandProgramReport(
                g, page, column, data.Length, spans.Count,
                eraseBlocks ? blocks : 0,
                eraseBlocks ? ((long)blocks * g.PagesPerBlock) - spans.Count : 0,
                includeSpare,
                Verified: true);
        });

    private readonly record struct Span(long Page, int Column, int Offset, int Length);

    private static int Stride(OnfiNandGeometry g, bool includeSpare) => includeSpare ? g.PageBytes + g.SpareBytes : g.PageBytes;

    private static IEnumerable<Span> Pages(OnfiNandGeometry g, long page, int column, int length, bool includeSpare)
    {
        int offset = 0;
        while (offset < length)
        {
            int take = Math.Min(Stride(g, includeSpare) - column, length - offset);
            yield return new Span(page++, column, offset, take);
            offset += take;
            column = 0;
        }
    }

    private static Result<Unit, JtagError> CheckRange(OnfiNandGeometry g, long page, int column, int length, bool includeSpare)
    {
        int stride = Stride(g, includeSpare);
        if (length is < 1 or > MaxImageBytes)
            return new JtagError.Validation("length", $"Transfer 1 to {MaxImageBytes} bytes.");
        if (column < 0 || column >= stride)
            return new JtagError.Validation("column", $"Column must be in 0..{stride - 1} for this part.");
        if (page < 0 || page >= g.TotalPages)
            return new JtagError.Validation("page", $"Page must be in 0..{g.TotalPages - 1} for this part.");
        long lastPage = page + (((long)column + length - 1) / stride);
        return lastPage >= g.TotalPages
            ? new JtagError.Validation("length", $"The range runs past the last page ({g.TotalPages - 1}).")
            : Unit.Value;
    }

    private static JtagError? Compare(OnfiNandGeometry g, Span span, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        int first = expected.CommonPrefixLength(actual);
        if (first == expected.Length)
            return null;
        int bits = 0;
        for (int i = first; i < expected.Length; i++)
            bits += BitOperations.PopCount((uint)(expected[i] ^ actual[i]));
        string ecc = g.EccBitsRequired is int n ? $"{n} bit(s) per 512 bytes" : "an unspecified amount";
        return new JtagError.DeviceMismatch(
            $"0x{expected[first]:X2} at page {span.Page} column {span.Column + first}",
            $"0x{actual[first]:X2}",
            $"NAND readback of page {span.Page} differs in {bits} bit(s), first at column {span.Column + first}. "
            + $"Many wrong bits mean the page was not blank or a data line is faulty; a stray bit can be normal raw NAND behaviour, since this part expects ECC of {ecc} and none is applied here.");
    }

    private static async ValueTask<Result<T, JtagError>> WithReleaseAsync<T>(INand8Bus bus, Func<ValueTask<Result<T, JtagError>>> body)
    {
        ArgumentNullException.ThrowIfNull(bus);
        Result<T, JtagError> result = await body().ConfigureAwait(false);
        _ = await bus.DeassertCeAsync(CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    private static async ValueTask<Result<OnfiNandGeometry, JtagError>> IdentifyAsync(INand8Bus bus, CancellationToken ct)
    {
        if ((await bus.SendCommandAsync(0xFF, ct).ConfigureAwait(false)).TryGetError(out JtagError? resetError))
            return resetError;
        if ((await RequireReadyAsync(bus, "Reset", ct).ConfigureAwait(false)).TryGetError(out JtagError? readyError))
            return readyError;

        if (!(await OnfiNand8Verifier.CommandAddressReadAsync(bus, 0x90, 0x20, 4, ct).ConfigureAwait(false)).TryGetValue(out byte[]? sig, out JtagError? sigError))
            return sigError;
        if (Encoding.ASCII.GetString(sig) != "ONFI")
        {
            return new JtagError.DeviceMismatch("ONFI", Convert.ToHexString(sig),
                "The ONFI signature was not read, so the geometry is unknown. Run the onfi-nand copper check to find the faulty line.");
        }

        if ((await bus.SendCommandAsync(0xEC, ct).ConfigureAwait(false)).TryGetError(out JtagError? cmdError))
            return cmdError;
        if ((await bus.SendAddressAsync(new byte[] { 0x00 }, ct).ConfigureAwait(false)).TryGetError(out JtagError? addrError))
            return addrError;
        if ((await RequireReadyAsync(bus, "Read Parameter Page", ct).ConfigureAwait(false)).TryGetError(out JtagError? pageReadyError))
            return pageReadyError;

        // The part repeats the parameter page so that a flipped bit in one copy is survivable.
        for (int copy = 0; copy < ParameterPageCopies; copy++)
        {
            if (!(await bus.ReadBytesAsync(ParameterPageLength, ct).ConfigureAwait(false)).TryGetValue(out byte[]? page, out JtagError? readError))
                return readError;
            ushort stored = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(ParameterPageLength - 2));
            if (page.AsSpan(0, 4).SequenceEqual("ONFI"u8) && OnfiNand8Verifier.ComputeOnfiCrc16(page.AsSpan(0, ParameterPageLength - 2)) == stored)
                return ParseGeometry(page);
        }

        return new JtagError.DeviceMismatch("a parameter page with a valid CRC", $"{ParameterPageCopies} corrupt copies",
            "No parameter page copy passed its CRC: bursts are being corrupted, so nothing was erased or written.");
    }

    /// <summary>Extracts and sanity-checks the geometry fields of a CRC-valid parameter page.</summary>
    internal static Result<OnfiNandGeometry, JtagError> ParseGeometry(ReadOnlySpan<byte> page)
    {
        if ((page[6] & 0x01) != 0)
            return new JtagError.DeviceMismatch("an 8-bit NAND", "a 16-bit NAND", "The part has a 16-bit data bus; only 8-bit NAND is supported.");

        uint data = BinaryPrimitives.ReadUInt32LittleEndian(page[80..]);
        ushort spare = BinaryPrimitives.ReadUInt16LittleEndian(page[84..]);
        uint pagesPerBlock = BinaryPrimitives.ReadUInt32LittleEndian(page[92..]);
        uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(page[96..]);
        int luns = page[100];
        int rowCycles = page[101] & 0x0F;
        int columnCycles = page[101] >> 4;
        if (data is < 512 or > 65536 || spare == 0 || pagesPerBlock is < 2 or > 65536 || blocks is < 2 or > (1 << 24)
            || luns is < 1 or > 16 || rowCycles is < 1 or > 4 || columnCycles is < 1 or > 2)
        {
            return new JtagError.DeviceMismatch("a plausible ONFI geometry",
                $"page {data}+{spare}, {pagesPerBlock} pages/block, {blocks} blocks, {luns} LUN(s), address cycles 0x{page[101]:X2}",
                "The parameter page describes a geometry this driver does not support.");
        }

        return new OnfiNandGeometry(
            Encoding.ASCII.GetString(page.Slice(32, 12)).Trim(),
            Encoding.ASCII.GetString(page.Slice(44, 20)).Trim(),
            (int)data, spare, (int)pagesPerBlock, (int)blocks, luns, columnCycles, rowCycles,
            page[112] == 0xFF ? null : page[112]);
    }

    private static async ValueTask<Result<Unit, JtagError>> RequireReadyAsync(INand8Bus bus, string after, CancellationToken ct)
    {
        if (!(await OnfiNand8Verifier.WaitReadyAsync(bus, ct).ConfigureAwait(false)).TryGetValue(out (bool Ready, bool Busy) rb, out JtagError? error))
            return error;
        return rb.Ready
            ? Unit.Value
            : new JtagError.DeviceMismatch($"R/B# high after {after}", "R/B# stayed low", $"R/B# never returned high after {after}.");
    }

    private static async ValueTask<Result<byte[], JtagError>> ReadPageAsync(
        INand8Bus bus, OnfiNandGeometry g, long page, int column, int length, CancellationToken ct)
    {
        if ((await bus.SendCommandAsync(0x00, ct).ConfigureAwait(false)).TryGetError(out JtagError? e1))
            return e1;
        if ((await bus.SendAddressAsync(g.Address(page, column), ct).ConfigureAwait(false)).TryGetError(out JtagError? e2))
            return e2;
        if ((await bus.SendCommandAsync(0x30, ct).ConfigureAwait(false)).TryGetError(out JtagError? e3))
            return e3;
        if ((await RequireReadyAsync(bus, "Read Page", ct).ConfigureAwait(false)).TryGetError(out JtagError? e4))
            return e4;

        byte[] data = new byte[length];
        for (int offset = 0; offset < length; offset += BusChunk)
        {
            if (!(await bus.ReadBytesAsync(Math.Min(BusChunk, length - offset), ct).ConfigureAwait(false)).TryGetValue(out byte[]? part, out JtagError? e5))
                return e5;
            part.CopyTo(data, offset);
        }

        return data;
    }

    /// <summary>Checks write protection and bad-block markers; changes nothing.</summary>
    private static async ValueTask<Result<Unit, JtagError>> CheckWritableAsync(
        INand8Bus bus, OnfiNandGeometry g, long firstBlock, int count, bool ignoreBadBlocks, CancellationToken ct)
    {
        if (!(await ReadStatusAsync(bus, ct).ConfigureAwait(false)).TryGetValue(out byte status, out JtagError? statusError))
            return statusError;
        if ((status & StatusNotProtected) == 0)
        {
            return new JtagError.DeviceMismatch("status WP# (bit 7) set", $"{status:X2}",
                "The NAND is write protected: WP# reads low. If WP# is wired to the scanned device, add it to the board file's 'hold' list as \"high\".");
        }

        if (ignoreBadBlocks)
            return Unit.Value;

        for (long block = firstBlock; block < firstBlock + count; block++)
        {
            // Vendors put the factory marker in the first spare byte of the first or the last page.
            long firstPage = block * g.PagesPerBlock;
            foreach (long page in (long[])[firstPage, firstPage + g.PagesPerBlock - 1])
            {
                if (!(await ReadPageAsync(bus, g, page, g.PageBytes, 1, ct).ConfigureAwait(false)).TryGetValue(out byte[]? marker, out JtagError? readError))
                    return readError;
                if (marker[0] != 0xFF)
                {
                    return new JtagError.DeviceMismatch($"0xFF bad-block marker in block {block}", $"0x{marker[0]:X2}",
                        $"Block {block} is marked bad (page {page}, first spare byte), so nothing was erased or written. "
                        + "If that byte is ordinary data from an earlier raw image, repeat with bad-block checking off.");
                }
            }
        }

        return Unit.Value;
    }

    private static async ValueTask<Result<Unit, JtagError>> EraseCheckedAsync(
        INand8Bus bus, OnfiNandGeometry g, long firstBlock, int count, bool ignoreBadBlocks, CancellationToken ct)
    {
        if ((await CheckWritableAsync(bus, g, firstBlock, count, ignoreBadBlocks, ct).ConfigureAwait(false)).TryGetError(out JtagError? checkError))
            return checkError;

        for (long block = firstBlock; block < firstBlock + count; block++)
        {
            if (ct.IsCancellationRequested)
                return Stopped("flash.erase_onfi_nand", $"before block {block}", block > firstBlock);
            if ((await bus.SendCommandAsync(0x60, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? e1))
                return e1;
            if ((await bus.SendAddressAsync(g.RowAddress(block * g.PagesPerBlock), CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? e2))
                return e2;
            if ((await bus.SendCommandAsync(0xD0, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? e3))
                return e3;
            if ((await FinishWriteAsync(bus, "erase", $"block {block}").ConfigureAwait(false)).TryGetError(out JtagError? e4))
                return e4;
        }

        return Unit.Value;
    }

    // A started page or erase is always carried through: cancelling between its command cycles would leave the array undefined.
    private static async ValueTask<Result<Unit, JtagError>> ProgramPageAsync(
        INand8Bus bus, OnfiNandGeometry g, long page, int column, ReadOnlyMemory<byte> data)
    {
        if ((await bus.SendCommandAsync(0x80, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? e1))
            return e1;
        if ((await bus.SendAddressAsync(g.Address(page, column), CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? e2))
            return e2;
        for (int offset = 0; offset < data.Length; offset += BusChunk)
        {
            if ((await bus.WriteBytesAsync(data.Slice(offset, Math.Min(BusChunk, data.Length - offset)), CancellationToken.None).ConfigureAwait(false))
                .TryGetError(out JtagError? e3))
                return e3;
        }

        if ((await bus.SendCommandAsync(0x10, CancellationToken.None).ConfigureAwait(false)).TryGetError(out JtagError? e4))
            return e4;
        return await FinishWriteAsync(bus, "program", $"page {page}").ConfigureAwait(false);
    }

    private static async ValueTask<Result<byte, JtagError>> ReadStatusAsync(INand8Bus bus, CancellationToken ct)
    {
        if ((await bus.SendCommandAsync(0x70, ct).ConfigureAwait(false)).TryGetError(out JtagError? cmdError))
            return cmdError;
        if (!(await bus.ReadBytesAsync(1, ct).ConfigureAwait(false)).TryGetValue(out byte[]? status, out JtagError? readError))
            return readError;
        return status[0];
    }

    /// <summary>Waits for R/B# high and status RDY together, so an open (pulled-up) R/B# cannot fake completion.</summary>
    private static async ValueTask<Result<Unit, JtagError>> FinishWriteAsync(INand8Bus bus, string operation, string where)
    {
        var deadline = new BusyDeadline(MinBusyPolls, BusyTimeout);
        while (deadline.TryPoll())
        {
            if (!(await bus.SampleReadyBusyAsync(CancellationToken.None).ConfigureAwait(false)).TryGetValue(out bool ready, out JtagError? rbError))
                return rbError;
            if (!ready)
                continue;
            if (!(await ReadStatusAsync(bus, CancellationToken.None).ConfigureAwait(false)).TryGetValue(out byte status, out JtagError? statusError))
                return statusError;
            if ((status & StatusReady) == 0)
                continue;
            return (status & StatusFail) == 0
                ? Unit.Value
                : new JtagError.DeviceMismatch("status FAIL (bit 0) clear", $"{status:X2}",
                    $"The NAND reported that {operation} of {where} failed: the block is worn out or bad.");
        }

        var report = new RecoveryReport($"flash.{operation}_onfi_nand", "nand", SafeStateAttempted: false, SafeStateConfirmed: false,
            Guidance: "Do not replay automatically: read the affected block back and reconcile before retrying.");
        return new JtagError.OutcomeUnknown(report, $"The NAND stayed busy past the time limit during {operation} of {where}.");
    }

    private static JtagError Stopped(string operation, string where, bool changed) =>
        changed
            ? new JtagError.OutcomeUnknown(
                new RecoveryReport(operation, "nand", SafeStateAttempted: false, SafeStateConfirmed: false,
                    Guidance: "The operation is partly done. Read the affected blocks back before deciding how to continue."),
                $"Cancelled {where}; everything before that point has already been changed.")
            : new JtagError.Cancelled($"Cancelled {where}; nothing was changed.");
}
