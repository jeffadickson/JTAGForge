using RailwayForge;

namespace JTAGForge.Simulation;

/// <summary>
/// A physical fault injected into the virtual board so a test suite can prove it catches broken copper.
/// <satisfies id="JF-SIM-001"/>
/// </summary>
public closed record class BoardFault
{
    /// <summary>The pin is disconnected from its net: the chip no longer sees the FPGA and the pad floats.</summary>
    public sealed record class Open(string Pin) : BoardFault;

    /// <summary>The net is held at a fixed level (shorted to ground or to a rail).</summary>
    public sealed record class StuckAt(string Pin, bool Level) : BoardFault;

    /// <summary>Two nets are shorted together (wired-AND: any low driver pulls both low).</summary>
    public sealed record class BridgeShort(string PinA, string PinB) : BoardFault;

    /// <summary>Parses <c>open:PIN</c>, <c>stuck0:PIN</c>, <c>stuck1:PIN</c> or <c>short:PINA:PINB</c>.</summary>
    public static Result<BoardFault, JtagError> TryParse(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return new JtagError.Validation("fault", "A fault spec is required, for example open:MISO.");
        string[] parts = spec.Trim().Split(':', StringSplitOptions.TrimEntries);
        bool ok = parts.All(p => p.Length > 0);
        BoardFault? fault = !ok ? null : parts[0].ToLowerInvariant() switch
        {
            "open" when parts.Length == 2 => new Open(parts[1]),
            "stuck0" when parts.Length == 2 => new StuckAt(parts[1], false),
            "stuck1" when parts.Length == 2 => new StuckAt(parts[1], true),
            "short" when parts.Length == 3 => new BridgeShort(parts[1], parts[2]),
            _ => null,
        };
        return fault is null
            ? new JtagError.Validation("fault", $"Invalid fault '{spec}'. Use open:PIN, stuck0:PIN, stuck1:PIN or short:PINA:PINB.")
            : fault;
    }

    /// <summary>Parses a comma-separated list of fault specs (null or blank means none).</summary>
    public static Result<IReadOnlyList<BoardFault>, JtagError> ParseList(string? specs)
    {
        var faults = new List<BoardFault>();
        foreach (string spec in (specs ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryParse(spec).TryGetValue(out BoardFault? fault, out JtagError? error))
                return error;
            faults.Add(fault);
        }

        return faults;
    }
}
