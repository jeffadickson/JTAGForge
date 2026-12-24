using JTAGForge.Buses;
using JTAGForge.Commands;
using JTAGForge.Devices;
using JTAGForge.Sdk;
using RailwayForge;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>SPI NAND protection, bad-block and failure handling on the virtual PCB (simulated evidence, not bench results).</summary>
public class Phase10SpiNandProtectionTests
{
    private const JtagCapabilities Write = JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite;

    /// <summary>Passes transfers to the simulated chip, records them, and can change one on the way.</summary>
    private sealed class Tap(ISpiBus inner) : ISpiBus
    {
        public List<byte[]> Sent { get; } = [];

        public Func<byte[], byte[]?> Intercept { get; set; } = _ => null;

        public bool Changed => Sent.Any(t => t[0] is 0x1F or 0x06 or 0xD8 or 0x02 or 0x10);

        public ValueTask<Result<bool, JtagError>> SampleMisoIdleAsync(CancellationToken cancellationToken) => inner.SampleMisoIdleAsync(cancellationToken);

        public ValueTask<Result<byte[], JtagError>> TransferAsync(ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
        {
            Sent.Add(tx.ToArray());
            return Intercept(tx.ToArray()) is byte[] answer
                ? ValueTask.FromResult(new Result<byte[], JtagError>(answer))
                : inner.TransferAsync(tx, rxLength, cancellationToken);
        }
    }

    private static async Task<Tap> NandAsync(byte protection = 0)
    {
        var bus = new Tap(CopperRig.Create().NandBus());
        Ok(await bus.TransferAsync(new byte[] { 0x1F, 0xA0, protection }, 0, CancellationToken.None));
        bus.Sent.Clear();
        return bus;
    }

    /// <verifies id="JF-DEV-006"/>
    [Fact]
    public async Task Protected_part_is_refused_unchanged_until_unlock_is_asked_for()
    {
        Tap bus = await NandAsync(0x7E);
        var refused = Assert.IsType<JtagError.Validation>(Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, 64, 0, new byte[] { 1, 2 })));
        Assert.Contains("--unlock", refused.Message);
        Assert.False(bus.Changed);

        Assert.True(Ok(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, 64, 0, new byte[] { 1, 2 }, unlock: true)).Unlocked);
        Assert.Equal([0x1F, 0xA0, 0x06], Assert.Single(bus.Sent, t => t[0] == 0x1F)); // Other register bits are kept.

        // An unprotected part is not touched by unlock.
        bus.Sent.Clear();
        Assert.False(Ok(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, 64, 0, new byte[] { 3 }, unlock: true)).Unlocked);
        Assert.DoesNotContain(bus.Sent, t => t[0] == 0x1F);
    }

    /// <verifies id="JF-DEV-006"/>
    [Fact]
    public async Task Part_that_stays_protected_is_reported_before_any_erase()
    {
        Tap bus = await NandAsync(0x7C);
        bus.Intercept = t => t[0] == 0x1F ? [] : null; // WP# low: the register write is ignored.
        var error = Assert.IsType<JtagError.DeviceMismatch>(Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, 0, 0, new byte[] { 1 }, unlock: true)));
        Assert.Contains("WP#", error.Message);
        Assert.DoesNotContain(bus.Sent, t => t[0] is 0xD8 or 0x10);
    }

    /// <verifies id="JF-DEV-006"/>
    [Fact]
    public async Task Bad_block_is_refused_unchanged_and_chip_failures_are_reported()
    {
        const uint badPage = (1023 * 64) + 5; // Not the page that holds the marker.
        Tap bus = await NandAsync();
        Assert.Contains("Block 1023 is marked bad", Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, badPage, 0, new byte[] { 1 }, unlock: true)).Message);
        Assert.False(bus.Changed);

        Assert.Contains("erase of block 1023 failed", Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, badPage, 0, new byte[] { 1 }, ignoreBadBlocks: true)).Message);
        Assert.DoesNotContain(bus.Sent, t => t[0] == 0x10); // Stops after the failed erase.
        Assert.Contains($"program of page {badPage} failed",
            Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, badPage, 0, new byte[] { 1 }, eraseBlock: false, ignoreBadBlocks: true)).Message);
    }

    /// <verifies id="JF-DEV-006"/>
    [Theory]
    [InlineData(0xD8)]
    [InlineData(0x10)]
    public async Task Write_that_never_finishes_is_an_unknown_outcome(byte stuckAfter)
    {
        Tap bus = await NandAsync();
        bool stuck = false;
        bus.Intercept = t =>
        {
            stuck |= t[0] == stuckAfter;
            return stuck && t[0] == 0x0F ? [0x01] : null;
        };
        Assert.IsType<JtagError.OutcomeUnknown>(Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, 0, 0, new byte[] { 1 })));
    }

    /// <verifies id="JF-DEV-006"/>
    [Fact]
    public async Task Cancelling_or_a_bad_page_number_changes_nothing()
    {
        Tap bus = await NandAsync(0x7C);
        using var cancel = new CancellationTokenSource();
        bus.Intercept = t => { if (t[0] == 0x03) cancel.Cancel(); return t[0] == 0x03 ? [0xFF] : null; };
        Assert.IsType<JtagError.Cancelled>(Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, 0, 0, new byte[] { 1 }, unlock: true, cancellationToken: cancel.Token)));
        Assert.IsType<JtagError.Validation>(Err(await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, 0x100_0000, 0, new byte[] { 1 })));
        Assert.False(bus.Changed);
    }

    /// <verifies id="JF-DEV-006"/>
    [Fact]
    public async Task Command_and_script_pass_the_choices_through_on_a_hardware_probe()
    {
        using var bench = new Phase7RealBoardAndOnfiProgrammingTests.Bench();
        JtagHostContext host = Ok(bench.Host(Write));
        var client = new JtagForgeClient(host);
        var registry = new JtagCommandRegistry(host);
        var args = new Dictionary<string, string> { ["page"] = "128", ["hexData"] = "CAFE" };

        // The loopback board keeps its state between commands, like a real one.
        Assert.Equal(["0"], Ok(client.RunCameoScript("""
            let nand = jtag.chip_spi("spiNand").value()
            nand.transfer({ 0x1F, 0xA0, 0x7C })
            return #nand.transfer({ 0x1F, 0xA0, 0x7C }).value()
            """)).Values);
        Assert.Equal("VALIDATION", Err(await registry.InvokeAsync("flash.program_nand", args)).Code);
        Assert.Contains("\"unlocked\":true", Ok(await registry.InvokeAsync("flash.program_nand", new Dictionary<string, string>(args) { ["unlock"] = "true" })));

        args["page"] = "65472";
        Assert.Contains("marked bad", Err(await registry.InvokeAsync("flash.program_nand", args)).Message);
        Assert.Contains("failed", Err(await registry.InvokeAsync("flash.program_nand", new Dictionary<string, string>(args) { ["ignoreBadBlocks"] = "true" })).Message);
        Assert.Contains("marked bad", Ok(client.RunCameoScript(
            "return jtag.chip_spi(\"spiNand\").value().program_nand_page(65472, 0, { 1 }).issue().message")).Values[0]);
    }
}
