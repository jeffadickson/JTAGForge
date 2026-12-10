using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>Result of an I2C bus scan.</summary>
/// <param name="FoundAddresses">7-bit addresses that acknowledged.</param>
/// <param name="ProbedCount">Number of addresses probed.</param>
/// <param name="SclHighIdle">SCL level with both lines released.</param>
/// <param name="SdaHighIdle">SDA level with both lines released.</param>
public sealed record class I2cScanReport(IReadOnlyList<byte> FoundAddresses, int ProbedCount, bool SclHighIdle, bool SdaHighIdle);

/// <summary>
/// Finds I2C devices. It first requires both lines to read high when released (this catches stuck, shorted and open lines,
/// which would otherwise make every address look like an ACK or a NACK), then probes each address.
/// <satisfies id="JF-DEV-001"/>
/// </summary>
public static class I2cBusScanner
{
    /// <summary>The usable 7-bit address range 0x08 to 0x77.</summary>
    public static IReadOnlyList<byte> DefaultAddresses { get; } = [.. Enumerable.Range(0x08, 0x70).Select(a => (byte)a)];

    /// <summary>Probes <paramref name="addresses"/>; if <paramref name="expected"/> is given, each of those must acknowledge.</summary>
    public static async ValueTask<Result<I2cScanReport, JtagError>> ScanAsync(
        II2cBus bus, IReadOnlyList<byte> addresses, IReadOnlyList<byte>? expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(addresses);
        using var stage = Log.Stage("device.i2c.scan");

        if (!(await bus.SampleBusIdleAsync(cancellationToken).ConfigureAwait(false)).TryGetValue(out I2cIdleState? idle, out JtagError? idleError))
            return idleError;
        if (!idle.SclHigh || !idle.SdaHigh)
        {
            return new JtagError.DeviceMismatch("SCL and SDA high when released", $"SCL={(idle.SclHigh ? "high" : "low")}, SDA={(idle.SdaHigh ? "high" : "low")}",
                "A released I2C line reads low: it is stuck low, shorted to another net, open (floating), or the pull-up is missing.");
        }

        var found = new List<byte>();
        foreach (byte address in addresses)
        {
            if (!(await bus.ProbeAddressAsync(address, cancellationToken).ConfigureAwait(false)).TryGetValue(out bool acked, out JtagError? probeError))
                return probeError;
            if (acked)
                found.Add(address);
        }

        foreach (byte want in expected ?? [])
        {
            if (!found.Contains(want))
            {
                return new JtagError.DeviceMismatch($"0x{want:X2} acknowledging", "no acknowledge",
                    $"I2C device 0x{want:X2} did not acknowledge: SCL or SDA may be open or shorted, or the device is unpowered.");
            }
        }

        return new I2cScanReport(found, addresses.Count, idle.SclHigh, idle.SdaHigh);
    }
}
