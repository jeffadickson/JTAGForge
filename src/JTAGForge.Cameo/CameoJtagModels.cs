using Cameo.Runtime.Interop;
using FpgaLoader.Abstractions.Transports;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.Tap;

namespace JTAGForge.CameoJtag;

/// <summary>Structured error surfaced to Cameo-JTAG scripts inside <c>Result&lt;T, JtagErrorInfo&gt;</c>.</summary>
/// <param name="Code">Stable machine-readable error code (e.g. <c>UNAUTHORIZED</c>, <c>SAFETY_VIOLATION</c>, <c>DEVICE_MISMATCH</c>).</param>
/// <param name="Message">Actionable diagnostic message.</param>
[HostRecord(Name = "JtagErrorInfo")]
public sealed record CameoJtagError(string Code, string Message);

/// <summary>Discovered TAP device record exposed to Cameo-JTAG scripts.</summary>
/// <param name="Index">Zero-based TAP index (TDO-nearest first).</param>
/// <param name="IdCode">32-bit IDCODE value, or 0 for BYPASS-only devices.</param>
/// <param name="IdCodeHex">Hexadecimal IDCODE string (e.g. <c>0x0000081B</c>) or <c>BYPASS</c>.</param>
/// <param name="IrLength">Instruction register length when matched, or 0.</param>
/// <param name="MatchedEntity">Matched BSDL entity name, or empty string when unmatched.</param>
[HostRecord(Name = "DiscoveredTap")]
public sealed record CameoDiscoveredTap(
    int Index,
    long IdCode,
    string IdCodeHex,
    int IrLength,
    string MatchedEntity);

/// <summary>SPI NOR copper verification report exposed to Cameo-JTAG scripts.</summary>
/// <param name="ManufacturerId">JEDEC manufacturer byte.</param>
/// <param name="MemoryType">JEDEC memory type byte.</param>
/// <param name="CapacityCode">JEDEC capacity code byte.</param>
/// <param name="StatusRegister">Status register 1 value.</param>
/// <param name="SfdpValid">True when the JESD216 SFDP magic header was observed.</param>
/// <param name="SfdpMagic">Four-byte SFDP signature text.</param>
/// <param name="IdleMisoHigh">True when MISO read high with chip select released.</param>
[HostRecord(Name = "SpiNorReport")]
public sealed record CameoSpiNorReport(
    int ManufacturerId,
    int MemoryType,
    int CapacityCode,
    int StatusRegister,
    bool SfdpValid,
    string SfdpMagic,
    bool IdleMisoHigh);

/// <summary>SPI NAND copper verification report exposed to Cameo-JTAG scripts.</summary>
/// <param name="ManufacturerId">JEDEC manufacturer byte.</param>
/// <param name="DeviceId">JEDEC device ID byte.</param>
/// <param name="StatusRegister">Status/feature register value.</param>
[HostRecord(Name = "SpiNandReport")]
public sealed record CameoSpiNandReport(
    int ManufacturerId,
    int DeviceId,
    int StatusRegister);

/// <summary>Parallel 8-bit ONFI NAND copper verification report exposed to Cameo-JTAG scripts.</summary>
/// <param name="OnfiSignature">Four-character signature read at address 0x20 (expected <c>ONFI</c>).</param>
/// <param name="ManufacturerId">ONFI manufacturer byte.</param>
/// <param name="DeviceId">ONFI device byte.</param>
/// <param name="StatusRegister">Status register byte read via 0x70.</param>
/// <param name="ReadyBusyObservedReady">True when R/B# read ready after reset.</param>
/// <param name="BusyObserved">True when R/B# transitioned through busy during reset.</param>
/// <param name="ParameterPageCrcValid">True when the 256-byte Parameter Page CRC-16 matched.</param>
/// <param name="ComputedCrc">Computed ONFI CRC-16 value.</param>
/// <param name="ExpectedCrc">Expected CRC-16 stored in bytes 254..255 of the Parameter Page.</param>
[HostRecord(Name = "OnfiNandReport")]
public sealed record CameoOnfiNandReport(
    string OnfiSignature,
    int ManufacturerId,
    int DeviceId,
    int StatusRegister,
    bool ReadyBusyObservedReady,
    bool BusyObserved,
    bool ParameterPageCrcValid,
    int ComputedCrc,
    int ExpectedCrc);

/// <summary>I2C bus scan summary exposed to Cameo-JTAG scripts.</summary>
/// <param name="FoundAddresses">7-bit addresses that acknowledged.</param>
/// <param name="ProbedCount">Total number of addresses probed.</param>
/// <param name="SclHighIdle">True when SCL read high while released.</param>
/// <param name="SdaHighIdle">True when SDA read high while released.</param>
[HostRecord(Name = "I2cScanResult")]
public sealed record CameoI2cScanResult(
    int[] FoundAddresses,
    int ProbedCount,
    bool SclHighIdle,
    bool SdaHighIdle);

/// <summary>Compiled netlist safety summary exposed to Cameo-JTAG scripts.</summary>
/// <param name="TargetRefDes">Reference designator analyzed.</param>
/// <param name="LockedPins">Target pins tied to power, ground, or no-connect nets.</param>
/// <param name="LockedNets">Net names locked by the safety compiler.</param>
/// <param name="Forbidden">Complete list of forbidden pin and net identifiers.</param>
/// <param name="NetCount">Number of nets parsed from the netlist.</param>
[HostRecord(Name = "NetlistSafetySummary")]
public sealed record CameoNetlistSafetySummary(
    string TargetRefDes,
    string[] LockedPins,
    string[] LockedNets,
    string[] Forbidden,
    int NetCount);

/// <summary>Validated physical timing and voltage configuration set by a Cameo-JTAG script.</summary>
/// <param name="BoardName">Active board or probe label.</param>
/// <param name="TckHz">Configured JTAG TCK frequency in Hertz.</param>
/// <param name="IoVoltageV">Configured I/O reference voltage in Volts.</param>
/// <param name="TimeoutMs">Configured transaction timeout in milliseconds.</param>
[HostRecord(Name = "BoardProfile")]
public sealed record CameoBoardConfig(
    string BoardName,
    double TckHz,
    double IoVoltageV,
    double TimeoutMs);

/// <summary>SPI NOR programming summary exposed to Cameo-JTAG scripts.</summary>
/// <param name="Address">Starting 24-bit byte address.</param>
/// <param name="BytesProgrammed">Number of bytes written and verified.</param>
/// <param name="SectorsErased">Number of 4 KiB sectors erased.</param>
/// <param name="PagesProgrammed">Number of 256-byte page programs issued.</param>
/// <param name="Verified">True when readback matched byte-for-byte.</param>
[HostRecord(Name = "SpiNorProgramSummary")]
public sealed record CameoSpiNorProgramSummary(
    int Address,
    int BytesProgrammed,
    int SectorsErased,
    int PagesProgrammed,
    bool Verified);

/// <summary>SPI NAND page programming summary exposed to Cameo-JTAG scripts.</summary>
/// <param name="PageAddress">24-bit page address programmed.</param>
/// <param name="ColumnAddress">16-bit column offset within the page.</param>
/// <param name="BytesProgrammed">Number of bytes written and verified.</param>
/// <param name="BlockErased">True when a block erase preceded programming.</param>
/// <param name="Verified">True when readback matched byte-for-byte.</param>
/// <param name="Unlocked">True when block protection was found and cleared first.</param>
[HostRecord(Name = "SpiNandProgramSummary")]
public sealed record CameoSpiNandProgramSummary(
    int PageAddress,
    int ColumnAddress,
    int BytesProgrammed,
    bool BlockErased,
    bool Verified,
    bool Unlocked);

/// <summary>A <c>@test</c> declaration extracted from a Cameo-JTAG script AST.</summary>
/// <param name="Name">Declared test name.</param>
/// <param name="RequirementId">Optional linked ReqForge requirement ID.</param>
/// <param name="Line">1-based source line of the annotation.</param>
public sealed record class CameoTestDeclaration(string Name, string? RequirementId, int Line);

/// <summary>Declarative metadata extracted from <c>@board</c>, <c>@safety</c>, <c>@test</c>, and <c>@req</c> annotations.</summary>
/// <param name="Board">Optional target board name from <c>@board</c>.</param>
/// <param name="ForbiddenPins">Pins or nets declared forbidden via <c>@safety</c>.</param>
/// <param name="Tests">Declared <c>@test</c> entries.</param>
/// <param name="Requirements">Requirement IDs collected from <c>@req</c> and <c>@test</c>.</param>
public sealed record class CameoScriptAnnotations(
    string? Board,
    IReadOnlyList<string> ForbiddenPins,
    IReadOnlyList<CameoTestDeclaration> Tests,
    IReadOnlyList<string> Requirements)
{
    /// <summary>Empty annotation metadata.</summary>
    public static CameoScriptAnnotations Empty { get; } = new(null, [], [], []);
}

/// <summary>A structured assertion recorded by <c>jtag.assert_*</c> during script execution.</summary>
/// <param name="Name">Assertion label.</param>
/// <param name="Passed">True when the assertion succeeded.</param>
/// <param name="Detail">Optional human-readable detail or mismatch summary.</param>
/// <param name="File">Source file captured via <c>[CallerSpan]</c>.</param>
/// <param name="Line">1-based source line captured via <c>[CallerSpan]</c>.</param>
public sealed record class CameoTestAssertion(
    string Name,
    bool Passed,
    string Detail,
    string? File,
    int Line);

/// <summary>Full report produced by <see cref="CameoJtagEngine.Execute"/> and <see cref="CameoJtagEngine.PreflightSimulated"/>.</summary>
/// <param name="Values">String form of top-level values returned by the script.</param>
/// <param name="Warnings">Static type-checker warnings.</param>
/// <param name="Annotations">Declarative annotations extracted from the script AST.</param>
/// <param name="Assertions">Structured assertions recorded during script execution.</param>
/// <param name="AllAssertionsPassed">True when every recorded assertion passed.</param>
/// <param name="HardwareBatchCount">Total number of transport batches submitted during execution.</param>
/// <param name="Waveform">Optional exported FST waveform summary.</param>
/// <param name="IsSimulated">True when executed against a simulated transport or virtual PCB.</param>
/// <param name="TotalSleepMs">Total sleep time requested via <c>jtag.sleep</c> in milliseconds.</param>
public sealed record class CameoExecutionReport(
    IReadOnlyList<string> Values,
    IReadOnlyList<string> Warnings,
    CameoScriptAnnotations Annotations,
    IReadOnlyList<CameoTestAssertion> Assertions,
    bool AllAssertionsPassed,
    int HardwareBatchCount,
    FstExportSummary? Waveform,
    bool IsSimulated,
    double TotalSleepMs = 0.0);

/// <summary>Execution parameters for running a Cameo-JTAG script.</summary>
/// <param name="SafetyPolicy">Base pin safety policy enforced before any pin drive.</param>
/// <param name="GrantedCapabilities">Capabilities granted to this execution.</param>
/// <param name="Transport">Optional transport for chain/bus operations; null in pure preflight mode.</param>
/// <param name="Chain">Declared scan chain when <paramref name="Transport"/> is provided.</param>
/// <param name="Catalog">BSDL catalog used by <c>jtag.scan_chain</c>.</param>
/// <param name="BoardName">Logical board or probe name exposed in timing reports.</param>
/// <param name="IsSimulated">True when backed by a simulated probe or virtual PCB.</param>
/// <param name="FstOutputPath">Optional path where recorded BSR waveforms will be written as <c>.fst</c>.</param>
/// <param name="FstScope">Scope name inside the exported <c>.fst</c> file.</param>
/// <param name="MaxSteps">Deterministic Cameo VM step budget.</param>
/// <param name="CancellationToken">Cancellation token forwarded to transport operations.</param>
/// <param name="ModulePaths">Optional hermetic Cameo module search directories (for pluggable <c>chips/*.cameo</c> libraries).</param>
/// <param name="PinAliases">Optional board pin aliases resolved by <c>jtag.pin_alias</c> (e.g. <c>led0 -> L16</c>).</param>
/// <param name="Board">Chips described in the board file, if any.</param>
public sealed record class CameoExecutionContext(
    PinSafetyPolicy SafetyPolicy,
    JtagCapabilities GrantedCapabilities,
    IBatchedJtagTransport? Transport = null,
    IReadOnlyList<ChainTap>? Chain = null,
    IReadOnlyList<BsdlModel>? Catalog = null,
    string BoardName = "simulated",
    bool IsSimulated = true,
    string? FstOutputPath = null,
    string FstScope = "cameo_jtag",
    long MaxSteps = 2_000_000,
    CancellationToken CancellationToken = default,
    IReadOnlyList<string>? ModulePaths = null,
    IReadOnlyDictionary<string, string>? PinAliases = null,
    CameoBoard? Board = null);
