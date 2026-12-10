using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>What a JEDEC SPI NOR flash is expected to report.</summary>
/// <param name="ExpectedManufacturer">Expected JEDEC manufacturer byte, or null for any.</param>
/// <param name="ExpectedMemoryType">Expected memory type byte, or null for any.</param>
/// <param name="ExpectedCapacity">Expected capacity code, or null for any.</param>
/// <param name="RequireSfdp">Fail unless a JESD216 "SFDP" header is read.</param>
/// <param name="ExpectIdleMisoHigh">Fail unless MISO reads high with chip select released (board pull-up present).</param>
public sealed record class SpiNorExpectation(
    byte? ExpectedManufacturer = null,
    byte? ExpectedMemoryType = null,
    byte? ExpectedCapacity = null,
    bool RequireSfdp = true,
    bool ExpectIdleMisoHigh = false);

/// <summary>Result of a non-destructive SPI NOR copper check.</summary>
/// <param name="ManufacturerId">JEDEC manufacturer byte.</param>
/// <param name="MemoryType">Memory type byte.</param>
/// <param name="CapacityCode">Capacity code byte.</param>
/// <param name="StatusRegister">Status register 1.</param>
/// <param name="SfdpValid">True when the SFDP signature was read.</param>
/// <param name="SfdpMagic">The four bytes read from SFDP address 0 as text.</param>
/// <param name="IdleMisoHigh">MISO level with chip select released.</param>
public sealed record class SpiNorCopperReport(
    byte ManufacturerId,
    byte MemoryType,
    byte CapacityCode,
    byte StatusRegister,
    bool SfdpValid,
    string? SfdpMagic,
    bool IdleMisoHigh);

/// <summary>
/// Proves the copper between a scanned device and a JEDEC SPI NOR flash without erasing or programming: idle MISO level,
/// JEDEC ID (0x9F), status (0x05) and the JESD216 SFDP signature (0x5A).
/// <satisfies id="JF-DEV-001"/>
/// <satisfies id="JF-DEV-002"/>
/// </summary>
public static class JedecSpiNorVerifier
{
    /// <summary>Runs the check over <paramref name="bus"/>.</summary>
    public static async ValueTask<Result<SpiNorCopperReport, JtagError>> VerifyAsync(
        ISpiBus bus, SpiNorExpectation expectation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(expectation);
        using var stage = Log.Stage("device.spinor.verify");

        if (!(await bus.SampleMisoIdleAsync(cancellationToken).ConfigureAwait(false)).TryGetValue(out bool idleHigh, out JtagError? idleError))
            return idleError;
        if (expectation.ExpectIdleMisoHigh && !idleHigh)
        {
            return new JtagError.DeviceMismatch("MISO high while idle", "MISO low",
                "MISO reads low with chip select released: MISO is open, shorted to ground or the board pull-up is missing.");
        }

        if (!(await bus.TransferAsync(new byte[] { 0x9F }, 3, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte[]? id, out JtagError? idError))
            return idError;
        if (AllEqual(id, 0x00))
        {
            return new JtagError.DeviceMismatch("a JEDEC ID", "00 00 00",
                "Read 00 00 00: MISO is stuck low or shorted, or the flash is unpowered or held in reset.");
        }

        if (AllEqual(id, 0xFF))
        {
            return new JtagError.DeviceMismatch("a JEDEC ID", "FF FF FF",
                "Read FF FF FF: nothing answered. Check CS#, SCK and MOSI continuity, flash power, and MISO stuck high.");
        }

        if (Mismatch(expectation.ExpectedManufacturer, id[0]) || Mismatch(expectation.ExpectedMemoryType, id[1]) || Mismatch(expectation.ExpectedCapacity, id[2]))
        {
            return new JtagError.DeviceMismatch(
                $"{Hex(expectation.ExpectedManufacturer)} {Hex(expectation.ExpectedMemoryType)} {Hex(expectation.ExpectedCapacity)}",
                $"{id[0]:X2} {id[1]:X2} {id[2]:X2}",
                "The JEDEC ID differs from the expected part: a data or clock line may be open or shorted, or the wrong flash is fitted.");
        }

        if (!(await bus.TransferAsync(new byte[] { 0x05 }, 1, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte[]? status, out JtagError? statusError))
            return statusError;

        if (!(await bus.TransferAsync(new byte[] { 0x5A, 0, 0, 0, 0 }, 4, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte[]? sfdp, out JtagError? sfdpError))
            return sfdpError;
        string magic = new([.. sfdp.Select(b => b is >= 0x20 and < 0x7F ? (char)b : '.')]);
        bool sfdpValid = magic == "SFDP";
        if (expectation.RequireSfdp && !sfdpValid)
        {
            return new JtagError.DeviceMismatch("SFDP", magic,
                "The JESD216 SFDP signature was not read although the JEDEC ID was valid: a multi-byte read is corrupting, so check SCK and MOSI for intermittent opens or shorts.");
        }

        return new SpiNorCopperReport(id[0], id[1], id[2], status[0], sfdpValid, magic, idleHigh);
    }

    private static bool AllEqual(byte[] data, byte value) => data.All(b => b == value);

    private static bool Mismatch(byte? expected, byte actual) => expected is byte e && e != actual;

    private static string Hex(byte? value) => value is byte b ? $"{b:X2}" : "??";
}
