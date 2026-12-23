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

/// <summary>One entry of the board file's <c>chips</c> list.</summary>
/// <param name="Spec">What the chip is and how to check it.</param>
/// <param name="Select">Chip-select pin, or null for I2C chips.</param>
/// <param name="Pins">SPI pins, or null for other chips.</param>
/// <param name="Address">7-bit I2C address, or null for other chips.</param>
/// <param name="Holds">Pins held high (true) or low (false).</param>
/// <param name="Parallel">Parallel memory pins, or null for other chips.</param>
public sealed record class ChipWiring(
    ChipSpec Spec, string? Select, SpiPinMap? Pins, byte? Address, IReadOnlyDictionary<string, bool> Holds, ParallelPinMap? Parallel = null);

/// <summary>
/// The external chips that <c>copper.*</c> and <c>flash.*</c> commands can reach, from a board file or the virtual bench.
/// <satisfies id="JF-DEV-004"/>
/// <satisfies id="JF-DEV-005"/>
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

    /// <summary>Other chips: serial RAM, EEPROM, chips with readable registers, and chips to leave alone.</summary>
    public IReadOnlyList<ChipWiring> Chips { get; init; } = [];

    /// <summary>Describes the virtual bench's chips.</summary>
    internal static CopperDeviceMap FromVirtualBoard(VirtualPcbBoard board) => new CopperDeviceMap
    {
        SpiNor = new(board.NorPins, board.NorExpectation, NoHolds),
        SpiNand = new(board.NandPins, board.NandExpectation, NoHolds),
        OnfiNand = new(board.OnfiPins, board.OnfiExpectation, NoHolds),
        I2c = new(board.I2cPins, board.ExpectedI2cAddresses, NoHolds),
        Chips =
        [
            new(new ChipSpec("sram", ChipKind.SpiSram, SizeBytes: VirtualPcbBoard.SramBytes), board.SramPins.ChipSelectN, board.SramPins, null, NoHolds),
            new(new ChipSpec("fram", ChipKind.SpiFram, SizeBytes: VirtualPcbBoard.FramBytes), board.FramPins.ChipSelectN, board.FramPins, null, NoHolds),
            new(new ChipSpec("adc", ChipKind.Spi, Checks: [new("conversion (leading zeros)", [], 2, [0x00, 0x00], [0xF0, 0x00])]), board.AdcPins.ChipSelectN, board.AdcPins, null, NoHolds),
            new(new ChipSpec("eeprom", ChipKind.I2cEeprom, SizeBytes: 256, Checks: [new("byte 0", [0x00], 1)]), null, null, board.ExpectedI2cAddresses[0], NoHolds),
            new(new ChipSpec("parallel", ChipKind.ParallelSram, SizeBytes: 1 << board.ParallelPins.Address.Count), board.ParallelPins.CeN, null, null, NoHolds, board.ParallelPins),
            new(new ChipSpec("dac", ChipKind.KeepDeselected), board.DacSelect, null, null, NoHolds),
        ],
    }.WithOthersDeselected(pin => pin);

    /// <summary>
    /// Makes every chip's wiring hold all other chips' selects high. Chips often share clock and data lines, and one that
    /// is selected by accident takes the traffic as its own: a DAC would change its output.
    /// </summary>
    private CopperDeviceMap WithOthersDeselected(Func<string, string> identity)
    {
        string?[] all = [SpiNor?.Pins.ChipSelectN, SpiNand?.Pins.ChipSelectN, OnfiNand?.Pins.CeN, .. Chips.Select(c => c.Select)];
        string[] selects = [.. all.OfType<string>().DistinctBy(identity, StringComparer.OrdinalIgnoreCase)];

        IReadOnlyDictionary<string, bool> Merge(IReadOnlyDictionary<string, bool> holds, params string?[] own)
        {
            var taken = own.OfType<string>().Concat(holds.Keys).Select(identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var merged = new Dictionary<string, bool>(holds, StringComparer.OrdinalIgnoreCase);
            foreach (string select in selects.Where(s => !taken.Contains(identity(s))))
                merged[select] = true;
            return merged;
        }

        return this with
        {
            SpiNor = SpiNor is { } nor ? nor with { Holds = Merge(nor.Holds, nor.Pins.ChipSelectN) } : null,
            SpiNand = SpiNand is { } nand ? nand with { Holds = Merge(nand.Holds, nand.Pins.ChipSelectN) } : null,
            OnfiNand = OnfiNand is { } onfi ? onfi with { Holds = Merge(onfi.Holds, onfi.Pins.CeN) } : null,
            I2c = I2c is { } i2c ? i2c with { Holds = Merge(i2c.Holds) } : null,
            Chips = [.. Chips.Select(c => c with { Holds = Merge(c.Holds, c.Select) })],
        };
    }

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
            Chips = reader.Chips(devices.Chips, devices.I2c is not null),
        };
        reader.CheckSelectsStayHigh(map);
        return reader.Error is { } error ? error : map.WithOthersDeselected(reader.Identity);
    }

    /// <summary>Reads wiring entries, keeping the first error.</summary>
    private sealed class Reader(IReadOnlyDictionary<string, string> aliases, PinSafetyPolicy policy, BsdlCellGraph? graph)
    {
        private HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        private string device = "";
        private static readonly string[] ReservedNames = ["spiNor", "spiNand", "onfiNand", "i2c"];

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

        public IReadOnlyList<ChipWiring> Chips(IReadOnlyList<BoardChip>? chips, bool hasI2c)
        {
            var result = new List<ChipWiring>();
            var names = new HashSet<string>(ReservedNames, StringComparer.OrdinalIgnoreCase);
            foreach (BoardChip? c in chips ?? [])
            {
                Begin($"chips[{result.Count}]");
                if (c is null || string.IsNullOrWhiteSpace(c.Name) || !names.Add(c.Name.Trim()))
                {
                    Fail("name", "Every chip needs its own name, different from spiNor, spiNand, onfiNand and i2c.");
                    break;
                }

                device = $"chips.{c.Name.Trim()}";
                if (!Enum.TryParse(c.Kind, ignoreCase: true, out ChipKind kind) || !Enum.IsDefined(kind) || char.IsAsciiDigit(c.Kind![0]))
                {
                    Fail("kind", $"'{c.Kind}' is not one of spiSram, spiPsram, spiFram, spiMram, spiEeprom, spi, i2c, i2cSram, i2cFram, i2cEeprom, parallelSram, parallelFram, parallelMram or keepDeselected.");
                    break;
                }

                result.Add(Chip(c, kind, hasI2c));
            }

            return result;
        }

        private ChipWiring Chip(BoardChip c, ChipKind kind, bool hasI2c)
        {
            bool isI2c = kind is ChipKind.I2c or ChipKind.I2cSram or ChipKind.I2cFram or ChipKind.I2cEeprom;
            bool isParallel = kind is ChipKind.ParallelSram or ChipKind.ParallelFram or ChipKind.ParallelMram;
            bool isSpi = !isI2c && !isParallel && kind != ChipKind.KeepDeselected;
            string? select = isI2c ? null : Pin("cs", c.Cs, true);
            SpiPinMap? pins = null;
            byte? address = null;
            if (isSpi)
            {
                if (kind == ChipKind.Spi ? c.Mode is < 0 or > 3 : c.Mode is not (0 or 3))
                    Fail("mode", "Memories use SPI mode 0 or 3; other chips 0 to 3.");
                string? mosi = kind == ChipKind.Spi && string.IsNullOrWhiteSpace(c.Mosi) ? null : Pin("mosi", c.Mosi, true);
                pins = new SpiPinMap(select!, Pin("clk", c.Clk, true), mosi, Pin("miso", c.Miso, false), (SpiMode)c.Mode);
            }
            else if ((c.Clk ?? c.Mosi ?? c.Miso) is not null)
            {
                Fail("clk", $"A {c.Kind} chip has no clk, mosi or miso here.");
            }

            ParallelPinMap? parallel = null;
            int size = c.SizeBytes;
            if (isParallel)
            {
                IReadOnlyList<string> addressPins = c.AddressPins ?? [];
                IReadOnlyList<string> dataPins = c.DataPins ?? [];
                if (addressPins.Count is < 1 or > 24)
                    Fail("addressPins", "List 1 to 24 address pins, A0 first.");
                if (dataPins.Count is not (8 or 16))
                    Fail("dataPins", "List 8 or 16 data pins, D0 first.");
                parallel = new ParallelPinMap(select!, Pin("oe", c.Oe, true), Pin("we", c.We, true),
                    [.. addressPins.Select((p, i) => Pin($"addressPins[{i}]", p, true))], [.. dataPins.Select((p, i) => Pin($"dataPins[{i}]", p, true))]);
                size = (1 << Math.Min(addressPins.Count, 24)) * (dataPins.Count / 8);
                if (c.SizeBytes != 0 && c.SizeBytes != size)
                    Fail("sizeBytes", $"The address and data pins make {size} bytes, not {c.SizeBytes}. Omit sizeBytes for parallel memories.");
                if (c.Checks is { Count: > 0 })
                    Fail("checks", "Parallel memories are checked automatically.");
            }
            else if ((c.Oe ?? c.We) is not null || c.AddressPins is not null || c.DataPins is not null)
            {
                Fail("addressPins", $"Only parallel memories have oe, we, addressPins and dataPins, not {c.Kind}.");
            }

            if (isI2c)
            {
                if (!hasI2c)
                    Fail("kind", "An i2c chip needs the bus pins in devices.i2c.");
                if (c.Cs is not null)
                    Fail("cs", "An i2c chip has no chip select.");
                if (c.Address is not null && TryHex(c.Address, out byte[] a) && a is [<= 0x7F])
                    address = a[0];
                else
                    Fail("address", $"'{c.Address}' is not a 7-bit hex address such as 0x50.");
            }
            else if (c.Address is not null)
            {
                Fail("address", "Only i2c chips have an address.");
            }

            byte[]? id = null;
            if (!string.IsNullOrWhiteSpace(c.ExpectedId))
            {
                if (kind is not (ChipKind.SpiFram or ChipKind.SpiPsram))
                    Fail("expectedId", "Only spiFram and spiPsram have a standard ID. Use checks for this chip.");
                else if (!TryHex(c.ExpectedId, out id) || id.Length > (kind == ChipKind.SpiPsram ? 2 : 9))
                    Fail("expectedId", $"'{c.ExpectedId}' must be hex: up to 2 bytes for PSRAM, 9 for FRAM.");
            }

            RegisterCheck[] checks = [.. (c.Checks ?? []).Select((k, i) => Check(k, i, kind, pins?.Mosi is not null))];
            if (kind == ChipKind.Spi && checks.Length == 0)
                Fail("checks", "An spi chip needs at least one check. Use keepDeselected for a chip that cannot be read.");
            if (kind == ChipKind.KeepDeselected && checks.Length > 0)
                Fail("checks", "A keepDeselected chip is never accessed, so it cannot have checks.");
            var spec = new ChipSpec(c.Name!.Trim(), kind, id, size, c.PageBytes, checks);
            if (ChipMemory.FindLayoutProblem(spec, address) is var (field, message))
                Fail(field, message);
            return new(spec, select, pins, address, Holds(c.Hold), parallel);
        }

        private RegisterCheck Check(BoardChipCheck? k, int index, ChipKind kind, bool hasMosi)
        {
            string field = $"checks[{index}]";
            bool isI2c = kind is ChipKind.I2c or ChipKind.I2cSram or ChipKind.I2cFram or ChipKind.I2cEeprom;
            byte[] send = Bytes(k?.Send, $"{field}.send") ?? [];
            byte[]? expect = Bytes(k?.Expect, $"{field}.expect");
            byte[]? mask = Bytes(k?.Mask, $"{field}.mask");
            int read = k?.Read ?? 0;
            if (read is < 1 or > 64)
                Fail($"{field}.read", "Read 1 to 64 bytes. Checks must read something back.");
            if ((expect is not null && expect.Length != read) || (mask is not null && (expect is null || mask.Length != read)))
                Fail($"{field}.expect", "expect and mask must be as long as read, and mask needs expect.");
            if (send.Length > 16)
                Fail($"{field}.send", "Send at most 16 bytes.");
            if (isI2c && send.Length > 1)
                Fail($"{field}.send", "Send only a one-byte register address to an i2c chip. Longer writes can change it: two bytes set the output of some DACs.");
            if (kind == ChipKind.Spi && send.Length > 0 && !hasMosi)
                Fail($"{field}.send", "Sending needs a mosi pin.");
            return new RegisterCheck(string.IsNullOrWhiteSpace(k?.Name) ? $"check {index + 1}" : k.Name.Trim(), send, read, expect, mask);
        }

        private byte[]? Bytes(string? text, string field)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            if (TryHex(text, out byte[] bytes))
                return bytes;
            Fail(field, $"'{text}' is not hex bytes.");
            return null;
        }

        /// <summary>One name per physical pin, so a package pin and its port name compare equal.</summary>
        public string Identity(string pin) => graph is not null && graph.TryGetPin(pin, out PinCellBinding? binding) ? binding.PortName : pin;

        /// <summary>Rejects a hold that would select a second chip.</summary>
        public void CheckSelectsStayHigh(CopperDeviceMap map)
        {
            string?[] all = [map.SpiNor?.Pins.ChipSelectN, map.SpiNand?.Pins.ChipSelectN, map.OnfiNand?.Pins.CeN, .. map.Chips.Select(c => c.Select)];
            var selects = all.OfType<string>().Select(Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, bool> hold in new[] { map.SpiNor?.Holds, map.SpiNand?.Holds, map.OnfiNand?.Holds }
                .Concat(map.Chips.Select(c => (IReadOnlyDictionary<string, bool>?)c.Holds)).SelectMany(h => h ?? NoHolds))
            {
                if (!hold.Value && selects.Contains(Identity(hold.Key)))
                    Error ??= new JtagError.Validation("devices.hold", $"Board file: '{hold.Key}' is a chip select, so it cannot be held low while another chip is used.");
            }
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
