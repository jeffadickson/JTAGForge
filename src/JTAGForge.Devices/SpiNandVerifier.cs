using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>What a SPI NAND flash is expected to report.</summary>
/// <param name="ExpectedManufacturer">Expected manufacturer byte, or null for any.</param>
/// <param name="ExpectedDeviceId">Expected first device ID byte, or null for any.</param>
public sealed record class SpiNandExpectation(byte? ExpectedManufacturer = null, byte? ExpectedDeviceId = null);

/// <summary>Result of a non-destructive SPI NAND copper check.</summary>
/// <param name="ManufacturerId">Manufacturer byte.</param>
/// <param name="DeviceId">First device ID byte.</param>
/// <param name="StatusFeature">Status feature register (address 0xC0).</param>
public sealed record class SpiNandCopperReport(byte ManufacturerId, byte DeviceId, byte StatusFeature);

/// <summary>
/// Proves the copper to a SPI NAND flash without touching array data: Reset (0xFF), Read ID (0x9F, one dummy byte) and
/// Get Feature (0x0F, 0xC0).
/// <satisfies id="JF-DEV-001"/>
/// <satisfies id="JF-DEV-002"/>
/// </summary>
public static class SpiNandVerifier
{
    /// <summary>Runs the check over <paramref name="bus"/>.</summary>
    public static async ValueTask<Result<SpiNandCopperReport, JtagError>> VerifyAsync(
        ISpiBus bus, SpiNandExpectation expectation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(expectation);
        using var stage = Log.Stage("device.spinand.verify");

        if (!(await bus.TransferAsync(new byte[] { 0xFF }, 0, cancellationToken).ConfigureAwait(false)).TryGetValue(out _, out JtagError? resetError))
            return resetError;
        if (!(await bus.TransferAsync(new byte[] { 0x9F, 0x00 }, 2, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte[]? id, out JtagError? idError))
            return idError;

        if (id.All(b => b == 0x00))
        {
            return new JtagError.DeviceMismatch("a SPI NAND ID", "00 00",
                "Read 00 00: MISO is stuck low or shorted, or the NAND is unpowered.");
        }

        if (id.All(b => b == 0xFF))
        {
            return new JtagError.DeviceMismatch("a SPI NAND ID", "FF FF",
                "Read FF FF: nothing answered. Check CS#, SCK and MOSI continuity, NAND power, and MISO stuck high.");
        }

        if ((expectation.ExpectedManufacturer is byte m && m != id[0]) || (expectation.ExpectedDeviceId is byte d && d != id[1]))
        {
            return new JtagError.DeviceMismatch(
                $"{expectation.ExpectedManufacturer:X2} {expectation.ExpectedDeviceId:X2}", $"{id[0]:X2} {id[1]:X2}",
                "The SPI NAND ID differs from the expected part: a data or clock line may be open or shorted, or the wrong NAND is fitted.");
        }

        if (!(await bus.TransferAsync(new byte[] { 0x0F, 0xC0 }, 1, cancellationToken).ConfigureAwait(false)).TryGetValue(out byte[]? feature, out JtagError? featureError))
            return featureError;

        return new SpiNandCopperReport(id[0], id[1], feature[0]);
    }
}
