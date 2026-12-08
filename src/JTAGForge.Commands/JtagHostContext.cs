using FpgaLoader.Abstractions.Transports;
using JTAGForge.Bsdl;
using JTAGForge.Tap;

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
    private static readonly Lazy<BsdlModel> BenchModel = new(BoundaryScanSimulatedTransport.LoadBenchModel);

    /// <summary>Default read-only simulated host for the Tang Primer 20K Dock bench model.</summary>
    public static JtagHostContext ReadOnlySimulated { get; } = new(
        "simulated://tang-primer-20k",
        JtagCapabilities.ReadOnly,
        new PinSafetyPolicy(["VCC_3V3", "GND", "FPGA_DONE", "PWR_EN"]));

    /// <summary>Creates the probe transport. Pinned at startup; callers cannot choose an endpoint.</summary>
    public Func<IBatchedJtagTransport> TransportFactory { get; init; } = BoundaryScanSimulatedTransport.CreateTangPrimer20kBench;

    /// <summary>Declared scan chain (TDO-nearest first) used for sampling and EXTEST.</summary>
    public IReadOnlyList<ChainTap> Chain { get; init; } = [new ChainTap("U1", 8, BenchModel.Value, 0x0000081Bu)];

    /// <summary>BSDL catalog used to identify discovered devices.</summary>
    public IReadOnlyList<BsdlModel> Catalog { get; init; } = [BenchModel.Value];

    /// <summary>Directory that <c>bsdl.parse</c> may read BSDL files from; paths outside it are rejected.</summary>
    public string WorkspaceRoot { get; init; } = Directory.GetCurrentDirectory();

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

/// <summary>Result of <c>bsdl.parse</c>.</summary>
/// <param name="Entity">Entity name.</param>
/// <param name="IdCode">IDCODE pattern as 32 characters (MSB first), or null.</param>
/// <param name="InstructionLength">IR length.</param>
/// <param name="BoundaryLength">Boundary register length.</param>
/// <param name="PinCount">Pins with boundary cells.</param>
/// <param name="Instructions">Instruction names.</param>
/// <param name="Supports1149_6">True when the file uses IEEE 1149.6 constructs.</param>
/// <param name="DesignWarnings">DESIGN_WARNING text.</param>
public sealed record class BsdlSummary(
    string Entity,
    string? IdCode,
    int InstructionLength,
    int BoundaryLength,
    int PinCount,
    IReadOnlyList<string> Instructions,
    bool Supports1149_6,
    IReadOnlyList<string> DesignWarnings);

/// <summary>Result of <c>pin.sample</c>.</summary>
/// <param name="Tap">Sampled device index.</param>
/// <param name="Entity">Device entity.</param>
/// <param name="Pins">Logic level per port.</param>
public sealed record class PinSampleResult(int Tap, string Entity, IReadOnlyDictionary<string, bool> Pins);
