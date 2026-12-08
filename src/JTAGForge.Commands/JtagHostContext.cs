using JTAGForge.Bsdl;

namespace JTAGForge.Commands;

/// <summary>
/// Immutable host configuration fixed at startup: the probe endpoint, the granted capabilities and the safety fence.
/// <satisfies id="JF-MCP-001"/>
/// </summary>
/// <param name="ProbeEndpoint">Probe endpoint pinned at startup, for example <c>simulated://tang-primer-20k</c>.</param>
/// <param name="GrantedCapabilities">Capabilities granted for the host's lifetime.</param>
/// <param name="SafetyPolicy">Pin safety fence.</param>
public sealed record class JtagHostContext(
    string ProbeEndpoint,
    JtagCapabilities GrantedCapabilities,
    PinSafetyPolicy SafetyPolicy)
{
    /// <summary>Default read-only simulated host for the Tang Primer 20K Dock.</summary>
    public static JtagHostContext ReadOnlySimulated { get; } = new(
        "simulated://tang-primer-20k",
        JtagCapabilities.ReadOnly,
        new PinSafetyPolicy(["VCC_3V3", "GND", "FPGA_DONE", "PWR_EN"]));

    /// <summary>Returns a copy with additional capabilities granted.</summary>
    public JtagHostContext WithGranted(JtagCapabilities extra) =>
        this with { GrantedCapabilities = GrantedCapabilities | extra };
}

/// <summary>Result of <c>system.info</c>.</summary>
/// <param name="Name">Product name.</param>
/// <param name="Version">Product version.</param>
/// <param name="ProbeEndpoint">Pinned probe endpoint.</param>
/// <param name="GrantedCapabilities">Granted capabilities.</param>
/// <param name="Commands">Registered command identifiers.</param>
public sealed record class SystemInfo(
    string Name,
    string Version,
    string ProbeEndpoint,
    JtagCapabilities GrantedCapabilities,
    IReadOnlyList<string> Commands);
