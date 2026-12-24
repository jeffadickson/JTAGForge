using JTAGForge.Atpg;
using JTAGForge.Bsdl;
using JTAGForge.CameoJtag;
using JTAGForge.Commands;
using JTAGForge.Devices;
using JTAGForge.Netlist;
using JTAGForge.Tap;
using RailwayForge;

namespace JTAGForge.Sdk;

/// <summary>
/// Ergonomic C# facade over the shared <see cref="JtagCommandRegistry"/>; behaves identically to the CLI and MCP adapters.
/// <satisfies id="JF-SDK-001"/>
/// </summary>
public sealed class JtagForgeClient
{
    private readonly JtagCommandRegistry registry;

    /// <summary>Creates a client for <paramref name="host"/>.</summary>
    public JtagForgeClient(JtagHostContext host) => registry = new JtagCommandRegistry(host);

    /// <summary>Registered commands.</summary>
    public IReadOnlyList<JtagCommandDescriptor> Commands => registry.Descriptors;

    /// <summary>Describes the host.</summary>
    public Result<SystemInfo, JtagError> Info() => registry.GetSystemInfo();

    /// <summary>Validates a BSDL model.</summary>
    public Result<BsdlModel, JtagError> ValidateBsdl(BsdlModel model) => registry.ValidateBsdl(model);

    /// <summary>Parses BSDL text.</summary>
    public Result<BsdlSummary, JtagError> ParseBsdl(string bsdlText) => registry.ParseBsdlText(bsdlText);

    /// <summary>Parses a BSDL file inside the workspace root.</summary>
    public Result<BsdlSummary, JtagError> ParseBsdlFile(string path) => registry.ParseBsdlFile(path);

    /// <summary>Scans local USB buses for recognized JTAG probes.</summary>
    public Result<IReadOnlyList<DetectedProbe>, JtagError> ScanUsbProbes() => registry.ScanUsbProbes();

    /// <summary>Discovers the scan chain on the pinned probe.</summary>
    public ValueTask<Result<IReadOnlyList<DiscoveredDevice>, JtagError>> ScanChainAsync(CancellationToken cancellationToken = default) =>
        registry.ScanChainAsync(cancellationToken);

    /// <summary>Samples one device's pins without driving anything.</summary>
    public ValueTask<Result<PinSampleResult, JtagError>> SamplePinsAsync(int tapIndex = 0, CancellationToken cancellationToken = default) =>
        registry.SamplePinsAsync(tapIndex, cancellationToken);

    /// <summary>Checks whether a pin may be driven.</summary>
    public Result<Unit, JtagError> CheckPinSafety(string pin) => registry.CheckPinSafety(pin);

    /// <summary>Authorizes and safety-checks a pin drive without emitting any TCK edge.</summary>
    public Result<Unit, JtagError> DriveDryRun(string pin) => registry.PinDriveDryRun(pin);

    /// <summary>Runs hermetic Cameo-JTAG preflight.</summary>
    public Result<CameoPreflightResult, JtagError> Preflight(string source, string fileName = "script.cameo") =>
        registry.Preflight(source, fileName);

    /// <summary>Hermetically dry-runs a Cameo-JTAG script against an ephemeral simulated virtual PCB.</summary>
    public Result<CameoExecutionReport, JtagError> PreflightSimulated(
        string source,
        string fileName = "script.cameo",
        string? faultSpecs = null,
        string? fstPath = null,
        CancellationToken cancellationToken = default) =>
        registry.PreflightSimulated(source, fileName, faultSpecs, fstPath, cancellationToken);

    /// <summary>Executes a Cameo-JTAG script against the startup-pinned probe (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    public Result<CameoExecutionReport, JtagError> RunCameoScript(
        string source,
        string fileName = "script.cameo",
        string? faultSpecs = null,
        string? fstPath = null,
        CancellationToken cancellationToken = default) =>
        registry.RunCameoScript(source, fileName, faultSpecs, fstPath, cancellationToken);

    /// <summary>Parses a board netlist and derives the pin safety fence for <paramref name="refDes"/>.</summary>
    public Result<NetlistSafetyReport, JtagError> CheckNetlistSafety(
        string format, string source, string refDes, IEnumerable<string>? extraForbidden = null) =>
        registry.CheckNetlistSafety(format, source, refDes, extraForbidden);

    /// <summary>Verifies SPI NOR flash copper connectivity without writing.</summary>
    public ValueTask<Result<SpiNorCopperCommandResult, JtagError>> VerifySpiNorAsync(
        string? faultSpecs = null, string? fstPath = null, CancellationToken cancellationToken = default) =>
        registry.VerifySpiNorAsync(faultSpecs, fstPath, cancellationToken);

    /// <summary>Verifies SPI NAND flash copper connectivity without writing.</summary>
    public ValueTask<Result<SpiNandCopperReport, JtagError>> VerifySpiNandAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.VerifySpiNandAsync(faultSpecs, cancellationToken);

    /// <summary>Verifies 8-bit parallel ONFI NAND copper connectivity without writing.</summary>
    public ValueTask<Result<OnfiNandCopperReport, JtagError>> VerifyOnfiNandAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.VerifyOnfiNandAsync(faultSpecs, cancellationToken);

    /// <summary>Scans the I2C bus for acknowledging devices and verifies idle pull-ups.</summary>
    public ValueTask<Result<I2cScanReport, JtagError>> ScanI2cAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.ScanI2cAsync(faultSpecs, cancellationToken);

    /// <summary>Checks the copper to every described chip without changing stored data or outputs (requires ExtestDrive).</summary>
    public ValueTask<Result<CopperCheckReport, JtagError>> CheckAllChipsAsync(
        string? chip = null, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.CheckAllChipsAsync(chip, faultSpecs, cancellationToken);

    /// <summary>Reads an SPI, I2C or parallel SRAM, FRAM, MRAM or EEPROM (requires ExtestDrive).</summary>
    public ValueTask<Result<MemoryReadReport, JtagError>> ReadMemoryAsync(
        string chip, uint address, int length, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.ReadMemoryAsync(chip, address, length, faultSpecs, cancellationToken);

    /// <summary>Writes and verifies an SPI, I2C or parallel SRAM, FRAM, MRAM or EEPROM (requires ExtestDrive and FlashWrite).</summary>
    public ValueTask<Result<MemoryWriteReport, JtagError>> WriteMemoryAsync(
        string chip, uint address, byte[] data, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.WriteMemoryAsync(chip, address, data, faultSpecs, cancellationToken);

    /// <summary>Pattern-tests part of a memory, then restores its contents (requires ExtestDrive and FlashWrite).</summary>
    public ValueTask<Result<MemoryTestReport, JtagError>> TestMemoryAsync(
        string chip, uint address = 0, int length = 32, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.TestMemoryAsync(chip, address, length, faultSpecs, cancellationToken);

    /// <summary>Runs interconnect ATPG, diagnoses faults, and optionally exports SVF.</summary>
    public ValueTask<Result<AtpgRunCommandResult, JtagError>> RunInterconnectAtpgAsync(
        InterconnectAlgorithm algorithm = InterconnectAlgorithm.TrueComplement,
        string? faultSpecs = null,
        string? svfOutputPath = null,
        CancellationToken cancellationToken = default) =>
        registry.RunInterconnectAtpgAsync(algorithm, faultSpecs, svfOutputPath, cancellationToken);

    /// <summary>Discovers JTAG-to-JTAG nets in zero-netlist mode.</summary>
    public ValueTask<Result<DiscoveredNetlistReport, JtagError>> DiscoverNetsAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.DiscoverNetsAsync(faultSpecs, cancellationToken);

    /// <summary>Toggles one boundary-scan pin and reports correlated pins across the chain.</summary>
    public ValueTask<Result<PinBuzzReport, JtagError>> BuzzPinAsync(
        int tapIndex, string pin, int cycles = 4, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.BuzzPinAsync(tapIndex, pin, cycles, faultSpecs, cancellationToken);

    /// <summary>Captures a golden board signature (SAMPLE baseline, plus optional active connectivity).</summary>
    public ValueTask<Result<GoldenBoardSignature, JtagError>> CaptureGoldenSignatureAsync(
        bool includeConnectivity = false, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.CaptureGoldenSignatureAsync(includeConnectivity, faultSpecs, cancellationToken);

    /// <summary>Compares a candidate board signature against a golden board signature.</summary>
    public Result<GoldenDiffReport, JtagError> DiffGoldenSignatures(GoldenBoardSignature golden, GoldenBoardSignature candidate) =>
        registry.DiffGoldenSignatures(golden, candidate);

    /// <summary>Parses and validates SVF text.</summary>
    public Result<SvfSummary, JtagError> ParseSvf(string svfText) => registry.ParseSvfText(svfText);

    /// <summary>Parses and validates a workspace-confined <c>.svf</c> file.</summary>
    public Result<SvfSummary, JtagError> ParseSvfFile(string path) => registry.ParseSvfFile(path);

    /// <summary>Erases (optional), programs, and verifies JEDEC SPI NOR flash (requires ExtestDrive and FlashWrite).</summary>
    public ValueTask<Result<SpiNorProgramReport, JtagError>> ProgramSpiNorAsync(
        uint address, byte[] data, bool eraseSectors = true, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.ProgramSpiNorAsync(address, data, eraseSectors, faultSpecs, cancellationToken);

    /// <summary>Erases block (optional), programs a page, and verifies SPI NAND flash (requires ExtestDrive and FlashWrite).</summary>
    public ValueTask<Result<SpiNandProgramReport, JtagError>> ProgramSpiNandPageAsync(
        uint pageAddress, ushort columnAddress, byte[] data, bool eraseBlock = true, bool unlock = false, bool ignoreBadBlocks = false,
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.ProgramSpiNandPageAsync(pageAddress, columnAddress, data, eraseBlock, unlock, ignoreBadBlocks, faultSpecs, cancellationToken);

    /// <summary>Reads raw bytes from parallel ONFI NAND (requires ExtestDrive).</summary>
    public ValueTask<Result<OnfiNandReadReport, JtagError>> ReadOnfiNandAsync(
        long page, int column, int length, bool includeSpare = false, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.ReadOnfiNandAsync(page, column, length, includeSpare, faultSpecs, cancellationToken);

    /// <summary>Erases parallel ONFI NAND blocks (requires ExtestDrive and FlashWrite).</summary>
    public ValueTask<Result<OnfiNandEraseReport, JtagError>> EraseOnfiNandAsync(
        long firstBlock, int count = 1, bool ignoreBadBlocks = false, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.EraseOnfiNandAsync(firstBlock, count, ignoreBadBlocks, faultSpecs, cancellationToken);

    /// <summary>Erases (optional), programs, and verifies parallel ONFI NAND (requires ExtestDrive and FlashWrite).</summary>
    public ValueTask<Result<OnfiNandProgramReport, JtagError>> ProgramOnfiNandAsync(
        long page, int column, byte[] data, bool includeSpare = false, bool eraseBlocks = true, bool ignoreBadBlocks = false,
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        registry.ProgramOnfiNandAsync(page, column, data, includeSpare, eraseBlocks, ignoreBadBlocks, faultSpecs, cancellationToken);
}
