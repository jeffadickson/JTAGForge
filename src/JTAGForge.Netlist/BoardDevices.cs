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
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record class BoardDevices(
    BoardSpiDevice? SpiNor = null,
    BoardSpiDevice? SpiNand = null,
    BoardOnfiNandDevice? OnfiNand = null,
    BoardI2cDevice? I2c = null);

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
