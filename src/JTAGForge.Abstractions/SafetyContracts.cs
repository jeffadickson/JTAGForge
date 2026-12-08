using RailwayForge;

namespace JTAGForge;

/// <summary>Capabilities a host may grant. A host starts with <see cref="ReadOnly"/> only.</summary>
[Flags]
public enum JtagCapabilities
{
    /// <summary>No capabilities.</summary>
    None = 0,

    /// <summary>IDCODE, SAMPLE, BSDL inspection, planning and simulation.</summary>
    ReadOnly = 1,

    /// <summary>Drive pins through EXTEST.</summary>
    ExtestDrive = 2,

    /// <summary>Write non-volatile flash.</summary>
    FlashWrite = 4,

    /// <summary>Load an FPGA bridge bitstream.</summary>
    FpgaBridge = 8,
}

/// <summary>
/// Immutable pin safety fence: pins or nets that must never be driven.
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public sealed class PinSafetyPolicy
{
    private readonly HashSet<string> forbidden;

    /// <summary>Creates a policy forbidding the given pins and nets (case-insensitive).</summary>
    public PinSafetyPolicy(IEnumerable<string> forbiddenPinsAndNets)
    {
        ArgumentNullException.ThrowIfNull(forbiddenPinsAndNets);
        forbidden = new HashSet<string>(forbiddenPinsAndNets, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A policy that forbids nothing.</summary>
    public static PinSafetyPolicy Empty { get; } = new([]);

    /// <summary>The forbidden pins and nets.</summary>
    public IReadOnlyCollection<string> Forbidden => forbidden;

    /// <summary>Returns success when <paramref name="pinOrNet"/> may be driven.</summary>
    public Result<Unit, JtagError> CheckCanDrive(string pinOrNet)
    {
        if (string.IsNullOrWhiteSpace(pinOrNet))
            return new JtagError.Validation("pin", "Pin or net name is required.");
        if (forbidden.Contains(pinOrNet))
            return new JtagError.SafetyViolation(pinOrNet, $"'{pinOrNet}' is forbidden by the pin safety fence.");
        return Unit.Value;
    }
}
