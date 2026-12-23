using System.Globalization;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.Devices;
using JTAGForge.Netlist;
using JTAGForge.Simulation;
using RailwayForge;

namespace JTAGForge.Commands;

/// <summary>One chip: its pins, what it should report and which pins are held at a constant level.</summary>
/// <typeparam name="TPins">Pin map type.</typeparam>
/// <typeparam name="TExpectation">Expectation type.</typeparam>
/// <param name="Pins">Pin map.</param>
/// <param name="Expectation">What the chip should report.</param>
/// <param name="Holds">Pins held high (true) or low (false).</param>
public sealed record class DeviceWiring<TPins, TExpectation>(
    TPins Pins, TExpectation Expectation, IReadOnlyDictionary<string, bool> Holds);

/// <summary>
/// The external chips that <c>copper.*</c> and <c>flash.*</c> commands can reach, from a board file or the virtual bench.
/// <satisfies id="JF-DEV-004"/>
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public sealed record class CopperDeviceMap
{
    private static readonly IReadOnlyDictionary<string, bool> NoHolds = new Dictionary<string, bool>();

    /// <summary>SPI NOR flash, if fitted.</summary>
    public DeviceWiring<SpiPinMap, SpiNorExpectation>? SpiNor { get; init; }

    /// <summary>SPI NAND flash, if fitted.</summary>
    public DeviceWiring<SpiPinMap, SpiNandExpectation>? SpiNand { get; init; }

    /// <summary>Parallel ONFI NAND flash, if fitted.</summary>
    public DeviceWiring<Nand8PinMap, OnfiNandExpectation>? OnfiNand { get; init; }

    /// <summary>I2C bus and the addresses that must acknowledge, if fitted.</summary>
    public DeviceWiring<I2cPinMap, IReadOnlyList<byte>>? I2c { get; init; }

    /// <summary>Describes the virtual bench's chips.</summary>
    internal static CopperDeviceMap FromVirtualBoard(VirtualPcbBoard board) => new()
    {
        SpiNor = new(board.NorPins, board.NorExpectation, NoHolds),
        SpiNand = new(board.NandPins, board.NandExpectation, NoHolds),
        OnfiNand = new(board.OnfiPins, board.OnfiExpectation, NoHolds),
        I2c = new(board.I2cPins, board.ExpectedI2cAddresses, NoHolds),
    };

    /// <summary>
    /// Resolves aliases and checks a board file's <c>devices</c> section. With <paramref name="model"/> every pin must exist,
    /// be distinct, and (when driven) have an output cell and pass <paramref name="policy"/>.
    /// </summary>
    public static Result<CopperDeviceMap, JtagError> FromBoard(
        BoardDevices devices, IReadOnlyDictionary<string, string> aliases, PinSafetyPolicy policy, BsdlModel? model)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(aliases);
        ArgumentNullException.ThrowIfNull(policy);
        var reader = new Reader(aliases, policy, model is null ? null : new BsdlCellGraph(model));

        var map = new CopperDeviceMap
        {
            SpiNor = reader.Spi("spiNor", devices.SpiNor, 3) is var (pins, id, holds)
                ? new(pins, new SpiNorExpectation(id?[0], id?[1], id?[2], devices.SpiNor!.RequireSfdp, devices.SpiNor.ExpectIdleMisoHigh), holds)
                : null,
            SpiNand = reader.Spi("spiNand", devices.SpiNand, 2) is var (nandPins, nandId, nandHolds)
                ? new(nandPins, new SpiNandExpectation(nandId?[0], nandId?[1]), nandHolds)
                : null,
            OnfiNand = reader.Onfi(devices.OnfiNand),
            I2c = reader.I2c(devices.I2c),
        };
        return reader.Error is { } error ? error : map;
    }

    /// <summary>Reads wiring entries, keeping the first error.</summary>
    private sealed class Reader(IReadOnlyDictionary<string, string> aliases, PinSafetyPolicy policy, BsdlCellGraph? graph)
    {
        private HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        private string device = "";

        public JtagError? Error { get; private set; }

        public (SpiPinMap Pins, byte[]? Id, IReadOnlyDictionary<string, bool> Holds)? Spi(string name, BoardSpiDevice? d, int idBytes)
        {
            if (d is null)
                return null;
            Begin(name);
            if (d.Mode is not (0 or 3))
                Fail("mode", "SPI flash uses mode 0 or 3.");
            return (new SpiPinMap(Pin("cs", d.Cs, true), Pin("clk", d.Clk, true), Pin("mosi", d.Mosi, true), Pin("miso", d.Miso, false), (SpiMode)d.Mode),
                Id(d.ExpectedId, idBytes), Holds(d.Hold));
        }

        public DeviceWiring<Nand8PinMap, OnfiNandExpectation>? Onfi(BoardOnfiNandDevice? d)
        {
            if (d is null)
                return null;
            Begin("onfiNand");
            if (d.Io?.Count != 8)
                Fail("io", "List exactly eight data pins, IO0 first.");
            string[] io = [.. (d.Io ?? []).Select((p, i) => Pin($"io[{i}]", p, true))];
            var pins = new Nand8PinMap(
                Pin("ce", d.Ce, true), Pin("cle", d.Cle, true), Pin("ale", d.Ale, true),
                Pin("we", d.We, true), Pin("re", d.Re, true), Pin("rb", d.Rb, false), io);
            byte[]? id = Id(d.ExpectedId, 2);
            return new(pins, new OnfiNandExpectation(id?[0], id?[1]), Holds(d.Hold));
        }

        public DeviceWiring<I2cPinMap, IReadOnlyList<byte>>? I2c(BoardI2cDevice? d)
        {
            if (d is null)
                return null;
            Begin("i2c");
            var pins = new I2cPinMap(Pin("scl", d.Scl, true), Pin("sda", d.Sda, true));
            var addresses = new List<byte>();
            foreach (string text in d.ExpectedAddresses ?? [])
            {
                if (TryHex(text, out byte[] bytes) && bytes is [<= 0x7F])
                    addresses.Add(bytes[0]);
                else
                    Fail("expectedAddresses", $"'{text}' is not a 7-bit hex address such as 0x50.");
            }

            return new(pins, addresses, NoHolds);
        }

        private void Begin(string name)
        {
            device = name;
            used = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // Chips may share bus pins with each other.
        }

        private void Fail(string field, string message) =>
            Error ??= new JtagError.Validation($"devices.{device}.{field}", $"Board file devices.{device}.{field}: {message}");

        private string Pin(string field, string? name, bool driven)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                Fail(field, "A pin is required.");
                return "";
            }

            string pin = aliases.TryGetValue(name.Trim(), out string? target) ? target : name.Trim();
            string identity = pin;
            if (graph is not null)
            {
                if (!graph.TryGetPin(pin, out PinCellBinding? binding))
                {
                    Fail(field, $"'{pin}' is not a boundary-scan pin of {graph.Model.Entity}.");
                    return pin;
                }

                identity = binding.PortName;
                if (driven && graph.ApplyPinDrive(graph.BuildSafeBsrFrame(), pin, high: true, policy).TryGetError(out JtagError? driveError))
                    Fail(field, driveError.Message);
            }
            else if (driven && policy.CheckCanDrive(pin).TryGetError(out JtagError? fenceError))
            {
                Fail(field, fenceError.Message);
            }

            if (!used.Add(identity))
                Fail(field, $"'{pin}' is already used for another signal of this chip.");
            return pin;
        }

        private IReadOnlyDictionary<string, bool> Holds(IReadOnlyDictionary<string, string>? hold)
        {
            var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach ((string name, string level) in hold ?? new Dictionary<string, string>())
            {
                bool high = string.Equals(level, "high", StringComparison.OrdinalIgnoreCase);
                if (!high && !string.Equals(level, "low", StringComparison.OrdinalIgnoreCase))
                    Fail($"hold.{name}", $"'{level}' must be \"high\" or \"low\".");
                result[Pin($"hold.{name}", name, true)] = high;
            }

            return result;
        }

        private byte[]? Id(string? text, int length)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            if (TryHex(text, out byte[] bytes) && bytes.Length == length)
                return bytes;
            Fail("expectedId", $"'{text}' must be {length} hex bytes.");
            return null;
        }

        private static bool TryHex(string text, out byte[] bytes)
        {
            string s = text.Trim().Replace(" ", "", StringComparison.Ordinal);
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                s = s[2..];
            bytes = new byte[s.Length / 2];
            if (s.Length == 0 || (s.Length & 1) != 0)
                return false;
            for (int i = 0; i < bytes.Length; i++)
            {
                if (!byte.TryParse(s.AsSpan(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[i]))
                    return false;
            }

            return true;
        }
    }
}
