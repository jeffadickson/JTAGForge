using System.Globalization;
using FpgaLoader.Abstractions.Transports;
using JTAGForge.Atpg;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.Devices;
using JTAGForge.Netlist;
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
    private static readonly Lazy<BsdlModel> DockBenchModel = new(BoundaryScanSimulatedTransport.LoadTangPrimer20kDockBenchModel);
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

    /// <summary>Optional async hardware/network transport opener (used for real USB/FTDI/CH347/XVC/RBB probes).</summary>
    public Func<CancellationToken, ValueTask<Result<IBatchedJtagTransport, JtagError>>>? AsyncTransportFactory { get; init; }

    /// <summary>Default TCK clock frequency in Hz for hardware probes.</summary>
    public uint ClockHz { get; init; } = 6_000_000;

    /// <summary>Board-level pin aliases (e.g. <c>led0 -> L16</c>) exposed to Cameo-JTAG scripts via <c>jtag.pin_alias</c>.</summary>
    public IReadOnlyDictionary<string, string> PinAliases { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional virtual copper-bench factory (only configured on simulated copper-bench hosts).</summary>
    public Func<IReadOnlyList<BoardFault>, Result<VirtualPcbBoard, JtagError>>? CopperBenchFactory { get; init; }

    /// <summary>External chips described by the board file, used by <c>copper.*</c> and <c>flash.*</c> on a real probe.</summary>
    public CopperDeviceMap? Devices { get; init; }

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

    /// <summary>
    /// Creates a simulated host modeled after the Sipeed Tang Primer 20K Dock (6 LEDs L16..C13, 5 buttons T10..C7,
    /// forbidden 27 MHz clock H11 and DDR3 pins). Uses the clean-room simulated BSDL, not a vendor file.
    /// </summary>
    public static JtagHostContext TangPrimer20kDockSimulated(JtagCapabilities granted = JtagCapabilities.ReadOnly)
    {
        BoardDefinition? boardDef = TryLoadBundledBoard("tang-primer-20k-dock.json");
        PinSafetyPolicy policy = boardDef?.CompileSafetyPolicy()
            ?? new PinSafetyPolicy(["H11", "CLK27", "VCC_3V3", "GND"]);
        IReadOnlyDictionary<string, string> aliases = boardDef?.PinAliases ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["led0"] = "L16", ["led1"] = "L14", ["led2"] = "N14", ["led3"] = "N16", ["led4"] = "A13", ["led5"] = "C13",
            ["btn0"] = "T10", ["btn1"] = "T3", ["btn2"] = "T2", ["btn3"] = "D7", ["btn4"] = "C7",
            ["uart_rx"] = "T13", ["uart_tx"] = "M11", ["clk27"] = "H11",
        };

        return new("simulated://tang-primer-20k-dock", granted, policy)
        {
            TransportFactory = BoundaryScanSimulatedTransport.CreateTangPrimer20kDockBench,
            Chain = [new ChainTap("U1", 8, DockBenchModel.Value, 0x0000081Bu)],
            Catalog = [DockBenchModel.Value],
            PinAliases = aliases,
            ClockHz = boardDef?.DefaultClockHz ?? 6_000_000u,
        };
    }

    /// <summary>
    /// Builds a startup-pinned host context for a physical or network probe (<c>ftdi://</c>, <c>ch347://</c>,
    /// <c>xvc://</c>, <c>rbb://</c>, <c>usb://auto</c>, or <c>simulated://</c>) with optional vendor <c>.bsd</c>
    /// and declarative board definition JSON (<c>--board-file</c>).
    /// </summary>
    public static Result<JtagHostContext, JtagError> FromHardwareConfig(
        string? probeEndpoint,
        string? bsdlPath = null,
        string? boardFilePath = null,
        JtagCapabilities granted = JtagCapabilities.ReadOnly,
        uint? clockHz = null)
    {
        BoardDefinition? boardDef = null;
        if (!string.IsNullOrWhiteSpace(boardFilePath))
        {
            if (!BoardDefinition.ParseFile(boardFilePath).TryGetValue(out boardDef, out JtagError? boardErr))
                return boardErr;
        }

        string effectiveProbe = !string.IsNullOrWhiteSpace(probeEndpoint)
            ? probeEndpoint.Trim()
            : boardDef?.DefaultProbe ?? "usb://auto";
        if (HardwareProbeRegistry.ValidateEndpoint(effectiveProbe).TryGetError(out JtagError? epErr))
            return epErr;

        uint effectiveClock = clockHz ?? boardDef?.DefaultClockHz ?? 6_000_000u;
        if (effectiveClock == 0)
            return new JtagError.Validation("clockHz", "Clock frequency must be positive.");

        BsdlModel? bsdlModel = null;
        if (!string.IsNullOrWhiteSpace(bsdlPath))
        {
            if (!BsdlParser.ParseFile(bsdlPath).TryGetValue(out bsdlModel, out JtagError? bsdlErr))
                return bsdlErr;
        }

        PinSafetyPolicy policy = boardDef?.CompileSafetyPolicy() ?? new PinSafetyPolicy(["VCC_3V3", "GND"]);
        IReadOnlyDictionary<string, string> aliases = boardDef?.PinAliases
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        CopperDeviceMap? devices = null;
        if (boardDef?.Devices is { } declared
            && !CopperDeviceMap.FromBoard(declared, aliases, policy, bsdlModel).TryGetValue(out devices, out JtagError? devicesErr))
            return devicesErr;

        uint expectedId = ParseHexIdCode(boardDef?.ExpectedIdCodeHex);
        string refDes = boardDef?.TargetRefDes ?? "U1";
        IReadOnlyList<ChainTap> chain = bsdlModel is not null
            ? [new ChainTap(refDes, bsdlModel.InstructionLength, bsdlModel, expectedId)]
            : [];
        IReadOnlyList<BsdlModel> catalog = bsdlModel is not null ? [bsdlModel] : [];

        return new JtagHostContext(effectiveProbe, granted, policy)
        {
            AsyncTransportFactory = ct => HardwareProbeRegistry.OpenAsync(effectiveProbe, effectiveClock, ct),
            Chain = chain,
            Catalog = catalog,
            PinAliases = aliases,
            Devices = devices,
            ClockHz = effectiveClock,
        };
    }

    private static BoardDefinition? TryLoadBundledBoard(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "boards", fileName);
        if (!File.Exists(path))
            return null;
        return BoardDefinition.ParseFile(path).TryGetValue(out BoardDefinition? def, out _) ? def : null;
    }

    private static uint ParseHexIdCode(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return 0u;
        string s = hex.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint val) ? val : 0u;
    }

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

/// <summary>Result of <c>copper.check_all</c>.</summary>
/// <param name="Passed">Chips that answered correctly.</param>
/// <param name="Failed">Chips that did not answer, or answered wrongly.</param>
/// <param name="Inconclusive">Chips whose answer could also come from a stuck line.</param>
/// <param name="NotTested">Chips that were only kept deselected.</param>
/// <param name="Chips">Result per chip.</param>
public sealed record class CopperCheckReport(int Passed, int Failed, int Inconclusive, int NotTested, IReadOnlyList<ChipIntegrityResult> Chips);

/// <summary>Result of <c>atpg.run</c>, including optional exported SVF file metadata.</summary>
/// <param name="Report">Interconnect ATPG execution and fault diagnosis report.</param>
/// <param name="ExportedSvfPath">Written SVF file path when <c>svfOut</c> was requested, otherwise null.</param>
/// <param name="ExportedSvfCommands">Number of SVF commands written when <c>svfOut</c> was requested, otherwise null.</param>
public sealed record class AtpgRunCommandResult(InterconnectTestReport Report, string? ExportedSvfPath, int? ExportedSvfCommands);
