using JTAGForge.Netlist;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>Netlist importers and the netlist-derived pin safety fence.</summary>
public class NetlistAndSafetyTests
{
    private const string BoardJson = """
        {
          "board": "demo",
          "components": [ { "refdes": "U1", "part": "GW2A", "package": "PG256" }, { "refdes": "U2", "part": "W25Q32" } ],
          "nets": [
            { "name": "GND",      "pins": ["U1.A1", "U1.A2", "U2.4"] },
            { "name": "VCC_3V3",  "pins": ["U1.B1", "U2.8"] },
            { "name": "SPI_MISO", "pins": ["U1.K15", "U2.2"] },
            { "name": "NC",       "pins": ["U1.Z9"] }
          ]
        }
        """;

    private static string Ipc356()
    {
        static string Rec(string code, string net, string refdes, string pin) =>
            code + net.PadRight(14) + "   " + refdes.PadRight(6) + "-" + pin.PadRight(4) + "  D0200PA00X";
        return string.Join("\n",
            "P  JOB   demo",
            Rec("317", "GND", "U1", "A1"),
            Rec("317", "GND", "U2", "4"),
            Rec("327", "VCC_3V3", "U1", "B1"),
            Rec("317", "SPI_MISO", "U1", "K15"),
            Rec("317", "SPI_MISO", "U2", "2"),
            Rec("317", "N/C", "U1", "Z9"),
            "999");
    }

    private const string KiCad = """
        (export (version D)
          (components
            (comp (ref "U1") (value "GW2A") (footprint "BGA256"))
            (comp (ref "U2") (value "W25Q32")))
          (nets
            (net (code "1") (name "GND") (node (ref "U1") (pin "A1")) (node (ref "U2") (pin "4")))
            (net (code "2") (name "+3V3") (node (ref "U1") (pin "B1")) (node (ref "U2") (pin "8")))
            (net (code "3") (name "/spi/MISO") (node (ref "U1") (pin "K15")) (node (ref "U2") (pin "2")))
            (net (code "4") (name "unconnected-(U1-PadZ9)") (node (ref "U1") (pin "Z9")))))
        """;

    /// <verifies id="JF-SAFE-002"/>
    [Theory]
    [InlineData("GND", NetKind.Ground)]
    [InlineData("VSS", NetKind.Ground)]
    [InlineData("/pwr/AGND", NetKind.Ground)]
    [InlineData("VCC_3V3", NetKind.Power)]
    [InlineData("+3V3", NetKind.Power)]
    [InlineData("5V", NetKind.Power)]
    [InlineData("VDDIO", NetKind.Power)]
    [InlineData("NC", NetKind.NoConnect)]
    [InlineData("unconnected-(U1-PadZ9)", NetKind.NoConnect)]
    [InlineData("SPI_MISO", NetKind.Signal)]
    [InlineData("VCCINT_SENSE_OK", NetKind.Power)]
    [InlineData("NANDIO0", NetKind.Signal)]
    [InlineData("", NetKind.Signal)]
    public void Nets_are_classified_by_name(string name, NetKind expected) =>
        Assert.Equal(expected, NetlistImporters.ClassifyNet(name));

    /// <verifies id="JF-SAFE-002"/>
    [Theory]
    [InlineData("pcbforge")]
    [InlineData("ipc356")]
    [InlineData("kicad")]
    public void Every_format_yields_the_same_locked_pins(string format)
    {
        string source = format switch { "pcbforge" => BoardJson, "ipc356" => Ipc356(), _ => KiCad };

        BoardNetlist netlist = Ok(NetlistImporters.Parse(format, source));
        NetlistSafetyReport report = Ok(NetlistSafetyCompiler.CompilePolicy(netlist, "U1"));

        Assert.Contains("A1", report.LockedPins);
        Assert.Contains("B1", report.LockedPins);
        Assert.Contains("Z9", report.LockedPins);
        Assert.DoesNotContain("K15", report.LockedPins);
        Assert.True(report.Policy.CheckCanDrive("A1").IsError);
        Assert.True(report.Policy.CheckCanDrive("K15").IsOk);
        Assert.Equal(report.LockedPins.Count + report.LockedNets.Count, report.Forbidden.Count);
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Json_netlist_keeps_components_and_extra_forbidden_names_are_added()
    {
        BoardNetlist n = Ok(NetlistImporters.ParsePcbForgeJson(BoardJson));

        Assert.Equal("demo", n.BoardName);
        Assert.Equal("PG256", n.Components.Single(c => c.RefDes == "U1").Package);
        BoardNet gnd = n.Nets.Single(x => x.Name == "GND");
        Assert.Equal(NetKind.Ground, gnd.Kind);
        Assert.Equal(3, gnd.Pins.Count);

        NetlistSafetyReport report = Ok(NetlistSafetyCompiler.CompilePolicy(n, "u1", ["PWR_EN"]));
        Assert.Contains("PWR_EN", report.Forbidden);
        Assert.Contains("GND", report.LockedNets);
        Assert.Contains("VCC_3V3", report.LockedNets);
        Assert.True(report.Policy.CheckCanDrive("pwr_en").IsError);
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Kicad_names_and_footprints_are_read()
    {
        BoardNetlist n = Ok(NetlistImporters.ParseKiCadNetlist(KiCad));

        Assert.Equal("BGA256", n.Components.Single(c => c.RefDes == "U1").Package);
        Assert.Equal(NetKind.Power, n.Nets.Single(x => x.Name == "+3V3").Kind);
        Assert.Equal(NetKind.NoConnect, n.Nets.Single(x => x.Name.StartsWith("unconnected", StringComparison.Ordinal)).Kind);
    }

    /// <verifies id="JF-SAFE-002"/>
    [Theory]
    [InlineData("pcbforge", "{not json")]
    [InlineData("pcbforge", "{\"nets\": 3}")]
    [InlineData("pcbforge", "{\"nets\":[{\"name\":\"A\",\"pins\":[\"U1\"]}]}")]
    [InlineData("pcbforge", "{\"nets\":[{\"pins\":[\"U1.1\"]}]}")]
    [InlineData("ipc356", "")]
    [InlineData("ipc356", "P  JOB demo\n999")]
    [InlineData("kicad", "(export (nets")]
    [InlineData("kicad", "(foo)")]
    [InlineData("kicad", "(export (nets (net (code \"1\") (name \"A\") (node (ref \"U1\")))))")]
    [InlineData("kicad", "(export \"unterminated")]
    [InlineData("kicad", "))((")]
    [InlineData("eagle", "x")]
    public void Malformed_netlists_are_validation_errors(string format, string source) =>
        Assert.IsType<JtagError.Validation>(Err(NetlistImporters.Parse(format, source)));

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Compiling_for_an_unknown_device_or_blank_refdes_fails()
    {
        BoardNetlist n = Ok(NetlistImporters.ParsePcbForgeJson(BoardJson));

        Assert.IsType<JtagError.Validation>(Err(NetlistSafetyCompiler.CompilePolicy(n, "U9")));
        Assert.IsType<JtagError.Validation>(Err(NetlistSafetyCompiler.CompilePolicy(n, " ")));
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Deeply_nested_kicad_input_is_rejected_instead_of_overflowing_the_stack()
    {
        string deep = new string('(', 5000) + new string(')', 5000);
        Assert.IsType<JtagError.Validation>(Err(NetlistImporters.ParseKiCadNetlist(deep)));
    }
}
