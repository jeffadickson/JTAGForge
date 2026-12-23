using System.Text;
using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>What an ONFI NAND flash is expected to report.</summary>
/// <param name="ExpectedManufacturer">Expected manufacturer byte, or null for any.</param>
/// <param name="ExpectedDeviceId">Expected device ID byte, or null for any.</param>
/// <param name="RequireParameterPageCrc">Fail unless the parameter page CRC-16 is valid.</param>
/// <param name="RequireBusyPulse">Fail unless R/B# was seen low after Reset (a fast part may be ready before the first sample, so off by default).</param>
public sealed record class OnfiNandExpectation(
    byte? ExpectedManufacturer = null,
    byte? ExpectedDeviceId = null,
    bool RequireParameterPageCrc = true,
    bool RequireBusyPulse = false);

/// <summary>Result of a non-destructive ONFI NAND copper check.</summary>
/// <param name="OnfiSignature">Four bytes read from ID address 0x20.</param>
/// <param name="ManufacturerId">Manufacturer byte from ID address 0x00.</param>
/// <param name="DeviceId">Device byte from ID address 0x00.</param>
/// <param name="StatusRegister">Status register after command 0x70.</param>
/// <param name="ReadyBusyObservedReady">True when R/B# returned high after Reset.</param>
/// <param name="BusyObserved">True when R/B# was seen low after Reset.</param>
/// <param name="ParameterPageCrcValid">True when the parameter page CRC matched.</param>
/// <param name="ComputedCrc">CRC computed over the first 254 parameter page bytes.</param>
/// <param name="ExpectedCrc">CRC stored in the last two bytes of the parameter page.</param>
public sealed record class OnfiNandCopperReport(
    string OnfiSignature,
    byte ManufacturerId,
    byte DeviceId,
    byte StatusRegister,
    bool ReadyBusyObservedReady,
    bool BusyObserved,
    bool ParameterPageCrcValid,
    ushort ComputedCrc,
    ushort ExpectedCrc);

/// <summary>
/// Proves the copper to a parallel 8-bit ONFI NAND using only non-destructive operations: Reset (0xFF) with an R/B# poll,
/// Read ID at 0x20 (the "ONFI" signature) and 0x00, Read Status (0x70) and Read Parameter Page (0xEC) with its CRC-16.
/// Control lines, R/B# and every data line take part, so an open, stuck or shorted pin changes what is read.
/// <satisfies id="JF-DEV-001"/>
/// <satisfies id="JF-DEV-003"/>
/// </summary>
public static class OnfiNand8Verifier
{
    private const int MinReadyPolls = 16;
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMilliseconds(20);
    private const int ParameterPageLength = 256;

    /// <summary>ONFI CRC-16: polynomial 0x8005, initial value 0x4F4E, MSB first, no final XOR.</summary>
    public static ushort ComputeOnfiCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0x4F4E;
        foreach (byte b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x8005) : (ushort)(crc << 1);
        }

        return crc;
    }

    /// <summary>Runs the check over <paramref name="bus"/>. Chip enable is released afterwards even on failure.</summary>
    public static async ValueTask<Result<OnfiNandCopperReport, JtagError>> VerifyAsync(
        INand8Bus bus, OnfiNandExpectation expectation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(expectation);
        using var stage = Log.Stage("device.onfi.verify");

        Result<OnfiNandCopperReport, JtagError> result = await RunAsync(bus, expectation, cancellationToken).ConfigureAwait(false);
        _ = await bus.DeassertCeAsync(CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    internal static async ValueTask<Result<(bool Ready, bool Busy), JtagError>> WaitReadyAsync(INand8Bus bus, CancellationToken ct)
    {
        bool sawBusy = false;
        var deadline = new BusyDeadline(MinReadyPolls, ReadyTimeout);
        while (deadline.TryPoll())
        {
            if (!(await bus.SampleReadyBusyAsync(ct).ConfigureAwait(false)).TryGetValue(out bool ready, out JtagError? error))
                return error;
            if (ready)
                return (true, sawBusy);
            sawBusy = true;
        }

        return (false, true);
    }

    internal static async ValueTask<Result<byte[], JtagError>> CommandAddressReadAsync(
        INand8Bus bus, byte command, byte address, int count, CancellationToken ct)
    {
        if ((await bus.SendCommandAsync(command, ct).ConfigureAwait(false)).TryGetError(out JtagError? cmdError))
            return cmdError;
        if ((await bus.SendAddressAsync(new[] { address }, ct).ConfigureAwait(false)).TryGetError(out JtagError? addrError))
            return addrError;
        return await bus.ReadBytesAsync(count, ct).ConfigureAwait(false);
    }

    private static async ValueTask<Result<OnfiNandCopperReport, JtagError>> RunAsync(
        INand8Bus bus, OnfiNandExpectation expectation, CancellationToken ct)
    {
        // Reset, then wait for R/B# to return high.
        if ((await bus.SendCommandAsync(0xFF, ct).ConfigureAwait(false)).TryGetError(out JtagError? resetError))
            return resetError;
        if (!(await WaitReadyAsync(bus, ct).ConfigureAwait(false)).TryGetValue(out (bool Ready, bool Busy) rb, out JtagError? rbError))
            return rbError;
        if (!rb.Ready)
        {
            return new JtagError.DeviceMismatch("R/B# high after Reset", "R/B# stayed low",
                "R/B# never returned high after Reset: R/B# is stuck low or shorted, the NAND is unpowered, or a control line is stuck.");
        }

        if (expectation.RequireBusyPulse && !rb.Busy)
        {
            return new JtagError.DeviceMismatch("R/B# low after Reset", "R/B# never went low",
                "R/B# did not go busy after Reset: R/B# is stuck high, or CE#, CLE, WE# or IO0 are not reaching the NAND so Reset was never received.");
        }

        // ONFI signature at ID address 0x20.
        if (!(await CommandAddressReadAsync(bus, 0x90, 0x20, 4, ct).ConfigureAwait(false)).TryGetValue(out byte[]? sig, out JtagError? sigError))
            return sigError;
        string signature = Encoding.ASCII.GetString([.. sig.Select(b => b is >= 0x20 and < 0x7F ? b : (byte)'.')]);
        if (signature != "ONFI")
        {
            return new JtagError.DeviceMismatch("ONFI", $"{signature} ({Convert.ToHexString(sig)})",
                "The ONFI signature was not read. A control line (CE#, CLE, ALE, WE#, RE#) or a data line may be open, stuck or shorted, or the part is not ONFI.");
        }

        // Manufacturer and device ID at address 0x00.
        if (!(await CommandAddressReadAsync(bus, 0x90, 0x00, 2, ct).ConfigureAwait(false)).TryGetValue(out byte[]? id, out JtagError? idError))
            return idError;
        if ((expectation.ExpectedManufacturer is byte m && m != id[0]) || (expectation.ExpectedDeviceId is byte d && d != id[1]))
        {
            return new JtagError.DeviceMismatch(
                $"{expectation.ExpectedManufacturer:X2} {expectation.ExpectedDeviceId:X2}", $"{id[0]:X2} {id[1]:X2}",
                "The NAND ID differs from the expected part: a data line may be shorted or stuck, or the wrong part is fitted.");
        }

        // Status register.
        if ((await bus.SendCommandAsync(0x70, ct).ConfigureAwait(false)).TryGetError(out JtagError? statusCmdError))
            return statusCmdError;
        if (!(await bus.ReadBytesAsync(1, ct).ConfigureAwait(false)).TryGetValue(out byte[]? status, out JtagError? statusError))
            return statusError;
        if ((status[0] & 0x40) == 0)
        {
            return new JtagError.DeviceMismatch("status RDY (bit 6) set", $"{status[0]:X2}",
                "The status register does not report ready although R/B# is high: IO6 may be stuck low or R/B# may not be connected to this NAND.");
        }

        // Parameter page: command 0xEC, address 0x00, wait for tR, read 256 bytes and check CRC-16.
        if ((await bus.SendCommandAsync(0xEC, ct).ConfigureAwait(false)).TryGetError(out JtagError? ppCmdError))
            return ppCmdError;
        if ((await bus.SendAddressAsync(new byte[] { 0x00 }, ct).ConfigureAwait(false)).TryGetError(out JtagError? ppAddrError))
            return ppAddrError;
        if (!(await WaitReadyAsync(bus, ct).ConfigureAwait(false)).TryGetValue(out (bool Ready, bool Busy) ppRb, out JtagError? ppRbError))
            return ppRbError;
        if (!ppRb.Ready)
        {
            return new JtagError.DeviceMismatch("R/B# high after Read Parameter Page", "R/B# stayed low",
                "R/B# never returned high after the Read Parameter Page command.");
        }

        if (!(await bus.ReadBytesAsync(ParameterPageLength, ct).ConfigureAwait(false)).TryGetValue(out byte[]? page, out JtagError? pageError))
            return pageError;

        ushort computed = ComputeOnfiCrc16(page.AsSpan(0, ParameterPageLength - 2));
        ushort stored = (ushort)(page[ParameterPageLength - 2] | (page[ParameterPageLength - 1] << 8));
        bool crcValid = computed == stored && Encoding.ASCII.GetString(page, 0, 4) == "ONFI";
        if (expectation.RequireParameterPageCrc && !crcValid)
        {
            return new JtagError.DeviceMismatch($"CRC {computed:X4}", $"CRC {stored:X4}",
                "The parameter page CRC-16 is wrong: a data line is corrupting bursts (stuck, shorted or intermittently open).");
        }

        return new OnfiNandCopperReport(signature, id[0], id[1], status[0], rb.Ready, rb.Busy, crcValid, computed, stored);
    }
}
