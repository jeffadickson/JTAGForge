using System.Text.Json.Serialization;

namespace JTAGForge.Netlist;

/// <summary>
/// External chips wired to the target device, as written in a board file's <c>devices</c> section. Pins are package pins, BSDL
/// port names or board pin aliases. Unknown keys are rejected so a misspelt pin cannot be silently ignored.
/// <satisfies id="JF-DEV-004"/>
/// </summary>
/// <param name="SpiNor">SPI NOR flash.</param>
/// <param name="SpiNand">SPI NAND flash.</param>
/// <param name="OnfiNand">8-bit parallel ONFI NAND flash.</param>
/// <param name="I2c">I2C bus.</param>
/// <param name="Chips">Any other chips: serial RAM, EEPROM, chips with readable registers, and chips to leave alone.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record class BoardDevices(
    BoardSpiDevice? SpiNor = null,
    BoardSpiDevice? SpiNand = null,
    BoardOnfiNandDevice? OnfiNand = null,
    BoardI2cDevice? I2c = null,
    IReadOnlyList<BoardChip>? Chips = null);

/// <summary>
/// One chip in the <c>chips</c> list.
/// <satisfies id="JF-DEV-005"/>
/// </summary>
/// <param name="Name">Unique name used on the command line and in reports.</param>
/// <param name="Kind"><c>spiSram</c>, <c>spiPsram</c>, <c>spiFram</c>, <c>spiMram</c>, <c>spiEeprom</c>, <c>spi</c>,
/// <c>i2c</c>, <c>i2cSram</c>, <c>i2cFram</c>, <c>i2cEeprom</c>, <c>parallelSram</c>, <c>parallelFram</c>, <c>parallelMram</c> or <c>keepDeselected</c>.</param>
/// <param name="Cs">Chip select, active low (all kinds except I2C).</param>
/// <param name="Clk">SPI clock.</param>
/// <param name="Mosi">SPI data to the chip. May be omitted for <c>spi</c> chips that only send.</param>
/// <param name="Miso">SPI data from the chip.</param>
/// <param name="Mode">SPI mode: 0 or 3 for memories, 0 to 3 for <c>spi</c>.</param>
/// <param name="Address">7-bit I2C address in hex; the chip is on the bus described by <c>i2c</c>.</param>
/// <param name="ExpectedId">Expected ID in hex (<c>spiFram</c> and <c>spiPsram</c>).</param>
/// <param name="SizeBytes">Memory size, needed to read, write or test it. Parallel memories take it from their pins.</param>
/// <param name="PageBytes">EEPROM write page size from its datasheet (default 8, which is safe for larger pages).</param>
/// <param name="Checks">Register reads that must not change the chip.</param>
/// <param name="Hold">Pins held at <c>high</c> or <c>low</c> while this chip is used, such as byte enables of a 16-bit memory.</param>
/// <param name="Oe">Parallel output enable, active low.</param>
/// <param name="We">Parallel write enable, active low.</param>
/// <param name="AddressPins">Parallel address pins, A0 first.</param>
/// <param name="DataPins">Parallel data pins, D0 first: 8 or 16.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record class BoardChip(
    string? Name = null,
    string? Kind = null,
    string? Cs = null,
    string? Clk = null,
    string? Mosi = null,
    string? Miso = null,
    int Mode = 0,
    string? Address = null,
    string? ExpectedId = null,
    int SizeBytes = 0,
    int PageBytes = 8,
    IReadOnlyList<BoardChipCheck>? Checks = null,
    IReadOnlyDictionary<string, string>? Hold = null,
    string? Oe = null,
    string? We = null,
    IReadOnlyList<string>? AddressPins = null,
    IReadOnlyList<string>? DataPins = null);

/// <summary>One register read.</summary>
/// <param name="Name">Label for reports.</param>
/// <param name="Send">Hex bytes to send first: an SPI read command, or a one-byte I2C register address. Omit to only read.</param>
/// <param name="Read">Bytes to read, 1 to 64.</param>
/// <param name="Expect">Expected hex bytes. Omit to only report the value.</param>
/// <param name="Mask">Hex mask of the bits in <paramref name="Expect"/> that matter.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record class BoardChipCheck(string? Name = null, string? Send = null, int Read = 1, string? Expect = null, string? Mask = null);

/// <summary>Wiring of one SPI flash.</summary>
/// <param name="Cs">Chip select, active low.</param>
/// <param name="Clk">Clock.</param>
/// <param name="Mosi">Data to the flash.</param>
/// <param name="Miso">Data from the flash.</param>
/// <param name="Mode">SPI mode, 0 or 3 for flash parts.</param>
/// <param name="ExpectedId">Expected ID in hex: three bytes for NOR, two for NAND. Omit to accept any part.</param>
/// <param name="RequireSfdp">SPI NOR only: fail when the SFDP signature is missing (default true; set false for old parts).</param>
/// <param name="ExpectIdleMisoHigh">SPI NOR only: the board has a MISO pull-up, so an idle low level is a fault.</param>
/// <param name="Hold">Pins held at <c>high</c> or <c>low</c> throughout, such as WP#, HOLD# or another chip's select.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record class BoardSpiDevice(
    string? Cs = null,
    string? Clk = null,
    string? Mosi = null,
    string? Miso = null,
    int Mode = 0,
    string? ExpectedId = null,
    bool RequireSfdp = true,
    bool ExpectIdleMisoHigh = false,
    IReadOnlyDictionary<string, string>? Hold = null);

/// <summary>Wiring of one 8-bit parallel ONFI NAND.</summary>
/// <param name="Ce">Chip enable, active low.</param>
/// <param name="Cle">Command latch enable.</param>
/// <param name="Ale">Address latch enable.</param>
/// <param name="We">Write enable, active low.</param>
/// <param name="Re">Read enable, active low.</param>
/// <param name="Rb">Ready/busy.</param>
/// <param name="Io">Eight data pins, IO0 first.</param>
/// <param name="ExpectedId">Expected manufacturer and device ID, two hex bytes. Omit to accept any part.</param>
/// <param name="Hold">Pins held at <c>high</c> or <c>low</c> throughout, such as WP#.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record class BoardOnfiNandDevice(
    string? Ce = null,
    string? Cle = null,
    string? Ale = null,
    string? We = null,
    string? Re = null,
    string? Rb = null,
    IReadOnlyList<string>? Io = null,
    string? ExpectedId = null,
    IReadOnlyDictionary<string, string>? Hold = null);

/// <summary>Wiring of an I2C bus.</summary>
/// <param name="Scl">Clock.</param>
/// <param name="Sda">Data.</param>
/// <param name="ExpectedAddresses">7-bit addresses that must acknowledge, in hex (<c>0x50</c>).</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record class BoardI2cDevice(
    string? Scl = null,
    string? Sda = null,
    IReadOnlyList<string>? ExpectedAddresses = null);
