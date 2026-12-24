using System.Text.Json;
using System.Text.Json.Serialization;
using RailwayForge;

namespace JTAGForge.Netlist;

/// <summary>
/// Declarative board definition pairing a target probe, default clock, pin aliases (e.g. <c>led0 -> L16</c>),
/// safety-locked pins/nets (oscillators, DDR3, power rails), and an optional full <see cref="BoardNetlist"/>.
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
/// <param name="Name">Board identifier (e.g. <c>tang-primer-20k-dock</c>).</param>
/// <param name="Description">Human-readable description of the board and peripherals.</param>
/// <param name="DefaultProbe">Default JTAGForge probe URI (e.g. <c>ftdi://ft2232/A</c>).</param>
/// <param name="DefaultClockHz">Default TCK clock frequency in Hz.</param>
/// <param name="TargetRefDes">Reference designator of the primary JTAG device (e.g. <c>U1</c>).</param>
/// <param name="ExpectedIdCodeHex">Optional expected 32-bit IDCODE in hex (e.g. <c>0x0000081B</c>).</param>
/// <param name="PinAliases">Logical signal aliases mapped to physical package pins (case-insensitive).</param>
/// <param name="ForbiddenPins">Physical pins that must never be driven in EXTEST (clocks, DDR3, power controls).</param>
/// <param name="ForbiddenNets">Net names that must never be driven.</param>
/// <param name="Netlist">Optional board netlist for automatic power/ground/NC safety compilation.</param>
/// <param name="Devices">Optional external chips reachable by the <c>copper.*</c> and <c>flash.*</c> commands.</param>
public sealed record class BoardDefinition(
    string Name,
    string Description,
    string DefaultProbe,
    uint DefaultClockHz,
    string TargetRefDes,
    string? ExpectedIdCodeHex,
    IReadOnlyDictionary<string, string> PinAliases,
    IReadOnlyList<string> ForbiddenPins,
    IReadOnlyList<string> ForbiddenNets,
    BoardNetlist? Netlist = null,
    BoardDevices? Devices = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Compiles the complete <see cref="PinSafetyPolicy"/> for this board.</summary>
    public PinSafetyPolicy CompileSafetyPolicy()
    {
        var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in ForbiddenPins)
        {
            if (!string.IsNullOrWhiteSpace(p)) forbidden.Add(p.Trim());
        }

        foreach (string n in ForbiddenNets)
        {
            if (!string.IsNullOrWhiteSpace(n)) forbidden.Add(n.Trim());
        }

        if (Netlist is not null
            && NetlistSafetyCompiler.CompilePolicy(Netlist, TargetRefDes).TryGetValue(out NetlistSafetyReport? rep, out _))
        {
            foreach (string item in rep.Forbidden)
                forbidden.Add(item);
        }

        return new PinSafetyPolicy(forbidden);
    }

    /// <summary>Parses a <see cref="BoardDefinition"/> from JSON text.</summary>
    public static Result<BoardDefinition, JtagError> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new JtagError.Validation("boardFile", "Board definition JSON is empty.");

        try
        {
            BoardDefinition? def = JsonSerializer.Deserialize<BoardDefinition>(json, JsonOptions);
            if (def is null || string.IsNullOrWhiteSpace(def.Name))
                return new JtagError.Validation("boardFile", "Board definition requires a non-empty 'name'.");

            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (def.PinAliases is not null)
            {
                foreach (KeyValuePair<string, string> kv in def.PinAliases)
                    aliases[kv.Key] = kv.Value;
            }

            return def with
            {
                Description = def.Description ?? "",
                DefaultProbe = string.IsNullOrWhiteSpace(def.DefaultProbe) ? "usb://auto" : def.DefaultProbe,
                DefaultClockHz = def.DefaultClockHz == 0 ? 6_000_000u : def.DefaultClockHz,
                TargetRefDes = string.IsNullOrWhiteSpace(def.TargetRefDes) ? "U1" : def.TargetRefDes,
                PinAliases = aliases,
                ForbiddenPins = def.ForbiddenPins ?? [],
                ForbiddenNets = def.ForbiddenNets ?? [],
            };
        }
        catch (JsonException ex)
        {
            return new JtagError.Validation("boardFile", $"Invalid board definition JSON: {ex.Message}");
        }
    }

    /// <summary>Loads and parses a <see cref="BoardDefinition"/> JSON file from disk.</summary>
    public static Result<BoardDefinition, JtagError> ParseFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new JtagError.Validation("boardFile", "Board file path is required.");
        try
        {
            if (!File.Exists(path))
                return new JtagError.Validation("boardFile", $"Board file '{path}' was not found.");
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new JtagError.Validation("boardFile", $"Could not read board file '{path}': {ex.Message}");
        }
    }
}
