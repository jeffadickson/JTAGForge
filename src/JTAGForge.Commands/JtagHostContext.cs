using FpgaLoader.Abstractions.Transports;
using JTAGForge.Atpg;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.Devices;
using JTAGForge.Simulation;
using JTAGForge.Tap;
using RailwayForge;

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
    private static readonly Lazy<BsdlModel> CopperModel = new(VirtualPcbBoard.LoadCopperBenchModel);
    private static readonly Lazy<BsdlModel> InterconnectModel = new(VirtualInterconnectBoard.LoadInterconnectBenchModel);

    /// <summary>Default read-only simulated host for the Tang Primer 20K Dock bench model.</summary>
    public static JtagHostContext ReadOnlySimulated { get; } = new(
        "simulated://tang-primer-20k",
        JtagCapabilities.ReadOnly,
        new PinSafetyPolicy(["VCC_3V3", "GND", "FPGA_DONE", "PWR_EN"]));

    /// <summary>True when the pinned probe is a simulated endpoint.</summary>
    public bool IsSimulated => ProbeEndpoint.StartsWith("simulated://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Creates the probe transport. Pinned at startup; callers cannot choose an endpoint.</summary>
    public Func<IBatchedJtagTransport> TransportFactory { get; init; } = BoundaryScanSimulatedTransport.CreateTangPrimer20kBench;

    /// <summary>Optional virtual copper-bench factory (only configured on simulated copper-bench hosts).</summary>
    public Func<IReadOnlyList<BoardFault>, Result<VirtualPcbBoard, JtagError>>? CopperBenchFactory { get; init; }

    /// <summary>Optional virtual 2-TAP interconnect-bench factory (only configured on simulated interconnect-bench hosts).</summary>
    public Func<IReadOnlyList<BoardFault>, Result<VirtualInterconnectBoard, JtagError>>? InterconnectBenchFactory { get; init; }

    /// <summary>Declared scan chain (TDO-nearest first) used for sampling and EXTEST.</summary>
    public IReadOnlyList<ChainTap> Chain { get; init; } = [new ChainTap("U1", 8, BenchModel.Value, 0x0000081Bu)];

    /// <summary>BSDL catalog used to identify discovered devices.</summary>
    public IReadOnlyList<BsdlModel> Catalog { get; init; } = [BenchModel.Value];

    /// <summary>Directory that file-reading and waveform-export commands are confined to; paths outside it are rejected.</summary>
    public string WorkspaceRoot { get; init; } = Directory.GetCurrentDirectory();

    /// <summary>
    /// Creates a simulated host wired to the virtual copper-test bench (SPI NOR, SPI NAND, ONFI NAND, and I2C).
    /// Defaults to read-only capabilities; pass <see cref="JtagCapabilities.ExtestDrive"/> to enable copper verification.
    /// </summary>
    public static JtagHostContext CopperBenchSimulated(JtagCapabilities granted = JtagCapabilities.ReadOnly) =>
        new("simulated://copper-bench", granted, new PinSafetyPolicy(["PWR_EN", "M1"]))
        {
            TransportFactory = () =>
                VirtualPcbBoard.CreateCopperBench().TryGetValue(out VirtualPcbBoard? board, out JtagError? err)
                    ? board.Transport
                    : throw new InvalidOperationException($"Failed to initialize simulated copper bench: {err.Message}"),
            Chain = [new ChainTap("U1", 8, CopperModel.Value, 0x0000081Bu)],
            Catalog = [CopperModel.Value],
            CopperBenchFactory = faults => VirtualPcbBoard.CreateCopperBench(faults),
        };

    /// <summary>
    /// Creates a simulated host wired to the 2-TAP virtual interconnect bench (U1 + U2 with BUS_0..7, FAN_NET, LOOP_NET).
    /// Defaults to read-only capabilities; pass <see cref="JtagCapabilities.ExtestDrive"/> to enable ATPG driving.
    /// </summary>
    public static JtagHostContext InterconnectBenchSimulated(JtagCapabilities granted = JtagCapabilities.ReadOnly) =>
        new("simulated://interconnect-bench", granted, new PinSafetyPolicy(["PWR_EN", "M1", "VCC_3V3"]))
        {
            TransportFactory = () =>
                VirtualInterconnectBoard.Create().TryGetValue(out VirtualInterconnectBoard? board, out JtagError? err)
                    ? board.Transport
                    : throw new InvalidOperationException($"Failed to initialize simulated interconnect bench: {err.Message}"),
            Chain =
            [
                new ChainTap("U1", 8, InterconnectModel.Value, 0x1000081Bu),
                new ChainTap("U2", 8, InterconnectModel.Value, 0x2000081Bu),
            ],
            Catalog = [InterconnectModel.Value],
            InterconnectBenchFactory = faults => VirtualInterconnectBoard.Create(faults),
        };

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

/// <summary>Result of <c>copper.verify_spi_nor</c>, including optional exported FST waveform metadata.</summary>
/// <param name="Report">SPI NOR copper verification report.</param>
/// <param name="Waveform">Exported FST waveform summary when <c>fstPath</c> was requested, otherwise null.</param>
public sealed record class SpiNorCopperCommandResult(SpiNorCopperReport Report, FstExportSummary? Waveform);

/// <summary>Result of <c>atpg.run</c>, including optional exported SVF file metadata.</summary>
/// <param name="Report">Interconnect ATPG execution and fault diagnosis report.</param>
/// <param name="ExportedSvfPath">Written SVF file path when <c>svfOut</c> was requested, otherwise null.</param>
/// <param name="ExportedSvfCommands">Number of SVF commands written when <c>svfOut</c> was requested, otherwise null.</param>
public sealed record class AtpgRunCommandResult(InterconnectTestReport Report, string? ExportedSvfPath, int? ExportedSvfCommands);
