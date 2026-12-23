using JTAGForge.Buses;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Devices;

/// <summary>How a chip is checked without changing its contents or outputs.</summary>
public enum ChipKind
{
    /// <summary>SPI SRAM (23LC/23A family): mode register.</summary>
    SpiSram,

    /// <summary>SPI PSRAM (APS6404 family): ID only. It cannot be read or written over boundary scan; see <see cref="ChipMemory"/>.</summary>
    SpiPsram,

    /// <summary>SPI FRAM: write-enable latch toggle, optional ID.</summary>
    SpiFram,

    /// <summary>SPI MRAM: write-enable latch toggle.</summary>
    SpiMram,

    /// <summary>SPI EEPROM (25xx family): write-enable latch toggle.</summary>
    SpiEeprom,

    /// <summary>Any other SPI chip: the register reads listed for it.</summary>
    Spi,

    /// <summary>Any I2C chip: acknowledge, then the register reads listed for it.</summary>
    I2c,

    /// <summary>I2C SRAM, including battery-backed and EEPROM-backed SRAM.</summary>
    I2cSram,

    /// <summary>I2C FRAM.</summary>
    I2cFram,

    /// <summary>I2C EEPROM (24xx family).</summary>
    I2cEeprom,

    /// <summary>Asynchronous parallel SRAM: line test, then reads that compare addresses.</summary>
    ParallelSram,

    /// <summary>Asynchronous parallel FRAM: as SRAM.</summary>
    ParallelFram,

    /// <summary>Asynchronous parallel MRAM: as SRAM.</summary>
    ParallelMram,

    /// <summary>A chip that cannot be read back, such as a write-only DAC: never tested, only kept deselected.</summary>
    KeepDeselected,
}

/// <summary>Result of checking one chip.</summary>
public enum ChipCheckOutcome
{
    /// <summary>The chip answered correctly.</summary>
    Pass,

    /// <summary>The chip did not answer, or answered wrongly.</summary>
    Fail,

    /// <summary>Nothing is wrong, but the reading could also come from a stuck line.</summary>
    Inconclusive,

    /// <summary>The chip was deliberately not tested.</summary>
    NotTested,
}

/// <summary>One register read: bytes to send, bytes to read back and what they should be.</summary>
/// <param name="Name">Label for reports.</param>
/// <param name="Send">Read command (SPI) or register address (I2C). Must not change the chip.</param>
/// <param name="ReadLength">Bytes to read.</param>
/// <param name="Expect">Expected bytes, or null to only report them.</param>
/// <param name="Mask">Bits of <paramref name="Expect"/> that matter, or null for all.</param>
public sealed record class RegisterCheck(string Name, byte[] Send, int ReadLength, byte[]? Expect = null, byte[]? Mask = null);

/// <summary>What is known about one chip.</summary>
/// <param name="Name">Name in the board file.</param>
/// <param name="Kind">How it is checked.</param>
/// <param name="ExpectedId">Expected leading ID bytes (FRAM and PSRAM only).</param>
/// <param name="SizeBytes">Memory size, or 0 when not given.</param>
/// <param name="PageBytes">EEPROM write page size. The default is safe for larger pages, only slower.</param>
/// <param name="Checks">Extra register reads.</param>
public sealed record class ChipSpec(
    string Name, ChipKind Kind, byte[]? ExpectedId = null, int SizeBytes = 0, int PageBytes = 8, IReadOnlyList<RegisterCheck>? Checks = null);

/// <summary>A value that was read.</summary>
/// <param name="Name">What was read.</param>
/// <param name="Hex">Bytes in hex.</param>
public sealed record class RegisterReading(string Name, string Hex);

/// <summary>Result of checking one chip.</summary>
/// <param name="Chip">Chip name.</param>
/// <param name="Kind">Chip kind.</param>
/// <param name="Outcome">Outcome.</param>
/// <param name="Detail">What it means.</param>
/// <param name="Readings">Everything that was read.</param>
public sealed record class ChipIntegrityResult(
    string Chip, string Kind, ChipCheckOutcome Outcome, string Detail, IReadOnlyList<RegisterReading> Readings);

/// <summary>
/// First-pass copper checks that change neither stored data nor outputs: IDs, status registers and, where a chip has no ID,
/// setting and clearing its volatile write-enable latch. A pass needs MISO to be seen both high and low, so a stuck line that
/// happens to match an expected value is reported as inconclusive.
/// <satisfies id="JF-DEV-005"/>
/// </summary>
public static class ChipIntegrityVerifier
{
    private const byte WriteEnableLatch = 0x02;

    /// <summary>Checks an SPI chip.</summary>
    public static async ValueTask<Result<ChipIntegrityResult, JtagError>> VerifySpiAsync(ISpiBus bus, ChipSpec chip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(chip);
        using var stage = Log.Stage("device.chip.verify_spi");
        var run = new Run(chip, (tx, rx) => bus.TransferAsync(tx, rx, cancellationToken));

        switch (chip.Kind)
        {
            case ChipKind.SpiSram:
                byte[] mode = await run.ReadAsync("mode register", [0x05], 1).ConfigureAwait(false);
                if (run.Ended)
                    break;
                if (mode[0] == 0xFF)
                    run.Fail("The mode register read FF: nothing answered. Check CS#, SCK and MOSI continuity, power, and MISO stuck high.");
                else if (mode[0] is not (0x40 or 0x80))
                    run.Doubt($"The mode register read {mode[0]:X2}, not the power-up value 40. The chip may have been reconfigured, or MISO may be stuck. Run a memory test to be sure.");
                break;

            case ChipKind.SpiPsram:
                byte[] id = await run.ReadAsync("ID", [0x9F, 0, 0, 0], 2).ConfigureAwait(false);
                run.CheckId(id);
                if (!run.Ended && chip.ExpectedId is null && id[1] != 0x5D)
                    run.Doubt($"The chip answered {Convert.ToHexString(id)}, but the second byte is not the usual known-good-die mark 5D. Set expectedId if this part differs.");
                break;

            case ChipKind.SpiFram or ChipKind.SpiMram or ChipKind.SpiEeprom:
                if (chip.ExpectedId is { } expected)
                    run.CheckId(await run.ReadAsync("ID", [0x9F], expected.Length).ConfigureAwait(false));
                await ToggleWriteEnableAsync(run).ConfigureAwait(false);
                break;
        }

        await run.ChecksAsync().ConfigureAwait(false);
        return run.Finish(needsBothLevels: true);
    }

    /// <summary>Checks an I2C chip: both lines idle high, the address acknowledges, then the listed register reads.</summary>
    public static async ValueTask<Result<ChipIntegrityResult, JtagError>> VerifyI2cAsync(
        II2cBus bus, byte address, ChipSpec chip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(chip);
        using var stage = Log.Stage("device.chip.verify_i2c");
        var run = new Run(chip, (tx, rx) => bus.WriteReadAsync(address, tx, rx, cancellationToken));

        // The scan also rejects a bus whose lines do not idle high, where every address would seem to answer.
        run.Observe((await I2cBusScanner.ScanAsync(bus, [address], [address], cancellationToken).ConfigureAwait(false)).TryGetError(out JtagError? error) ? error : null);
        await run.ChecksAsync().ConfigureAwait(false);
        return run.Finish(needsBothLevels: false); // An acknowledge on an idle-high bus already proves both levels.
    }

    /// <summary>
    /// Checks a parallel memory without writing. First, with the chip deselected, every line must follow walking ones and zeros.
    /// Then each address line must change what is read, which proves that it reaches the chip. Memory whose contents are too
    /// uniform to show that is inconclusive. Write enable is only seen to be high here; proving it needs a memory test.
    /// </summary>
    public static async ValueTask<Result<ChipIntegrityResult, JtagError>> VerifyParallelAsync(IParallelBus bus, ChipSpec chip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(chip);
        using var stage = Log.Stage("device.chip.verify_parallel");
        ChipIntegrityResult Report(ChipCheckOutcome outcome, string detail, params RegisterReading[] readings) => new(chip.Name, chip.Kind.ToString(), outcome, detail, readings);

        if (!(await bus.FindLineFaultsAsync(cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<string>? faults, out JtagError? lineError))
            return lineError;
        if (faults.Count > 0)
            return Report(ChipCheckOutcome.Fail, $"With the chip deselected: {string.Join("; ", faults)}. The chip was not accessed.");

        uint mask = (1u << bus.AddressBits) - 1;
        uint[] bases = [0, mask, 0x5555_5555 & mask, 0xAAAA_AAAA & mask];
        uint[] addresses = [.. bases.SelectMany(b => Enumerable.Range(0, bus.AddressBits).Select(i => b ^ (1u << i)).Prepend(b))];
        if (!(await bus.ReadAsync(addresses, cancellationToken).ConfigureAwait(false)).TryGetValue(out uint[]? first, out JtagError? firstError))
            return firstError;
        if (!(await bus.ReadAsync(addresses, cancellationToken).ConfigureAwait(false)).TryGetValue(out uint[]? second, out JtagError? secondError))
            return secondError;
        if (!first.AsSpan().SequenceEqual(second))
            return Report(ChipCheckOutcome.Fail, "Two reads of the same addresses differ: the data lines are floating, or the chip is not selected or unpowered.");

        uint all = bus.DataBits == 32 ? uint.MaxValue : (1u << bus.DataBits) - 1;
        uint high = first.Aggregate(0u, (a, w) => a | w);
        uint low = first.Aggregate(0u, (a, w) => a | (~w & all));
        int stride = bus.AddressBits + 1;
        string[] unproven =
        [
            .. Enumerable.Range(0, bus.AddressBits).Where(i => bases.Select((_, b) => first[b * stride] != first[(b * stride) + 1 + i]).All(differs => !differs)).Select(i => $"A{i}"),
            .. Enumerable.Range(0, bus.DataBits).Where(i => ((high & low) >> i & 1) == 0).Select(i => $"D{i}"),
        ];
        var reading = new RegisterReading("first word", first[0].ToString(bus.DataBits == 8 ? "X2" : "X4", System.Globalization.CultureInfo.InvariantCulture));
        return unproven.Length == 0
            ? Report(ChipCheckOutcome.Pass, "Every address and data line reaches the chip. Write enable is not proven; that needs a memory test.", reading)
            : Report(ChipCheckOutcome.Inconclusive,
                $"No line is stuck or shorted, but the present contents do not prove {string.Join(", ", unproven)}. Blank memory looks like this, and so do open lines. Run a memory test to be sure.", reading);
    }

    /// <summary>
    /// Sets and clears the write-enable latch, reading it each time. This is a volatile flag; no data is written. It needs
    /// CS#, SCK, MOSI and MISO all working, and works on parts with no ID.
    /// </summary>
    private static async ValueTask ToggleWriteEnableAsync(Run run)
    {
        byte[] before = await run.ReadAsync("status", [0x05], 1).ConfigureAwait(false);
        if (run.Ended)
            return;
        if (before[0] is 0xFF)
        {
            run.Fail("The status register read FF: nothing answered. Check CS#, SCK and MOSI continuity, power, and MISO stuck high.");
            return;
        }

        await run.ReadAsync(null, [0x06], 0).ConfigureAwait(false);
        byte[] set = await run.ReadAsync("status after write enable", [0x05], 1).ConfigureAwait(false);

        // Always clear the latch, even when it did not read back as set.
        await run.ReadAsync(null, [0x04], 0).ConfigureAwait(false);
        byte[] cleared = await run.ReadAsync("status after write disable", [0x05], 1).ConfigureAwait(false);
        if (run.Ended)
            return;
        if (set[0] == 0xFF || (set[0] & WriteEnableLatch) == 0 || (cleared[0] & WriteEnableLatch) != 0)
        {
            run.Fail($"The write-enable flag did not set and clear (status {before[0]:X2}, {set[0]:X2}, {cleared[0]:X2}): "
                + "CS#, SCK, MOSI or MISO is open, stuck or shorted, or the chip is unpowered.");
        }
    }

    /// <summary>Collects readings and the first problem. After a failure every further step is skipped.</summary>
    private sealed class Run(ChipSpec chip, Func<byte[], int, ValueTask<Result<byte[], JtagError>>> transfer)
    {
        private readonly List<RegisterReading> readings = [];
        private JtagError? error;
        private string? failure;
        private string? doubt;
        private bool sawHigh;
        private bool sawLow;

        public bool Ended => error is not null || failure is not null;

        public void Fail(string detail) => failure ??= detail;

        public void Doubt(string detail) => doubt ??= detail;

        /// <summary>A mismatch is a finding about this chip; anything else (a lost probe, say) stops the whole run.</summary>
        public void Observe(JtagError? problem)
        {
            if (problem is JtagError.DeviceMismatch)
                Fail(problem.Message);
            else
                error ??= problem;
        }

        /// <summary>Reads, returning zeros once the run has ended.</summary>
        public async ValueTask<byte[]> ReadAsync(string? name, byte[] send, int length)
        {
            if (Ended)
                return new byte[length];
            if (!(await transfer(send, length).ConfigureAwait(false)).TryGetValue(out byte[]? data, out JtagError? problem))
            {
                Observe(problem);
                return new byte[length];
            }

            if (name is not null)
                readings.Add(new RegisterReading(name, Convert.ToHexString(data)));
            sawHigh |= data.Any(b => b != 0x00);
            sawLow |= data.Any(b => b != 0xFF);
            return data;
        }

        public void CheckId(byte[] id)
        {
            if (Ended)
                return;
            if (id.All(b => b == 0x00) || id.All(b => b == 0xFF))
                Fail($"The ID read {Convert.ToHexString(id)}: nothing answered, or MISO is stuck. Check all four SPI lines and power.");
            else if (chip.ExpectedId is { } expected && !id.AsSpan().StartsWith(expected))
                Fail($"The ID is {Convert.ToHexString(id)}, not {Convert.ToHexString(expected)}: a line is faulty or the wrong part is fitted.");
        }

        public async ValueTask ChecksAsync()
        {
            foreach (RegisterCheck check in chip.Checks ?? [])
            {
                byte[] data = await ReadAsync(check.Name, check.Send, check.ReadLength).ConfigureAwait(false);
                if (Ended)
                    return;
                for (int i = 0; check.Expect is { } expect && i < data.Length; i++)
                {
                    byte mask = check.Mask?[i] ?? 0xFF;
                    if ((data[i] & mask) != (expect[i] & mask))
                    {
                        Fail($"'{check.Name}' read {Convert.ToHexString(data)}, not {Convert.ToHexString(expect)}"
                            + (check.Mask is { } m ? $" (mask {Convert.ToHexString(m)})." : "."));
                        return;
                    }
                }
            }
        }

        public Result<ChipIntegrityResult, JtagError> Finish(bool needsBothLevels)
        {
            if (error is not null)
                return error;
            if (needsBothLevels && !(sawHigh && sawLow))
                Doubt("MISO never changed level, so a stuck line would look the same. Add a check whose answer contains both ones and zeros.");
            (ChipCheckOutcome outcome, string detail) =
                failure is not null ? (ChipCheckOutcome.Fail, failure)
                : doubt is not null ? (ChipCheckOutcome.Inconclusive, doubt)
                : (ChipCheckOutcome.Pass, "The chip answered correctly.");
            return new ChipIntegrityResult(chip.Name, chip.Kind.ToString(), outcome, detail, readings);
        }
    }
}
