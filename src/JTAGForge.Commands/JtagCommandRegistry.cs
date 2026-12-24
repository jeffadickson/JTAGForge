using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions.Transports;
using JTAGForge.Atpg;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.CameoJtag;
using JTAGForge.Devices;
using JTAGForge.Netlist;
using JTAGForge.Simulation;
using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Commands;

/// <summary>
/// Shared typed command registry reused by the CLI, JSON mode, MCP server and SDK.
/// Every command runs Authorize, then SafetyFence (where relevant), then Execute, short-circuiting on failure.
/// <satisfies id="JF-CMD-001"/>
/// <satisfies id="JF-MCP-001"/>
/// <satisfies id="JF-OBS-001"/>
/// </summary>
public sealed class JtagCommandRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly JtagHostContext host;

    /// <summary>Creates a registry bound to <paramref name="host"/>.</summary>
    public JtagCommandRegistry(JtagHostContext host)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.host = host;
        Descriptors =
        [
            new("system.info", "Describe the host, pinned probe and granted capabilities.", JtagCapabilities.ReadOnly),
            new("bsdl.validate", "Validate a BSDL model supplied as JSON.", JtagCapabilities.ReadOnly),
            new("bsdl.parse", "Parse and validate BSDL text (source) or a BSDL file inside the workspace (path).", JtagCapabilities.ReadOnly),
            new("chain.scan", "Reset the pinned probe's chain and discover devices by IDCODE/BYPASS.", JtagCapabilities.ReadOnly),
            new("pin.sample", "Sample a device's boundary register without driving any pin.", JtagCapabilities.ReadOnly),
            new("pin.check_safety", "Check whether a pin or net may be driven.", JtagCapabilities.ReadOnly),
            new("cameo.preflight", "Type-check and hermetically run a Cameo-JTAG script (optionally dry-running against the virtual PCB with simulate=true).", JtagCapabilities.ReadOnly),
            new("cameo.run", "Type-check and execute a Cameo-JTAG script against the startup-pinned probe (supports buses, safety fence, assertions, and optional .fst export).", JtagCapabilities.ExtestDrive),
            new("pin.drive_dryrun", "Authorize and safety-check a pin drive without emitting any TCK edge.", JtagCapabilities.ExtestDrive),
            new("netlist.safety_check", "Parse a board netlist (pcbforge, ipc356, or kicad) and derive the pin safety fence for a target device.", JtagCapabilities.ReadOnly),
            new("copper.verify_spi_nor", "Verify SPI NOR flash copper connectivity (idle MISO, JEDEC ID, status, SFDP) without writing.", JtagCapabilities.ExtestDrive),
            new("copper.verify_spi_nand", "Verify SPI NAND flash copper connectivity (reset, JEDEC ID, status) without writing.", JtagCapabilities.ExtestDrive),
            new("copper.verify_onfi_nand", "Verify 8-bit parallel ONFI NAND copper connectivity (reset, R/B#, ONFI signature, ID, status, CRC-16) without writing.", JtagCapabilities.ExtestDrive),
            new("copper.scan_i2c", "Scan the I2C bus for acknowledging devices and verify idle SCL/SDA pull-ups.", JtagCapabilities.ExtestDrive),
            new("copper.check_all", "Check the copper to every described chip (or one: chip) using only IDs, status registers and other reads that change no data or outputs.", JtagCapabilities.ExtestDrive),
            new("memory.read", "Read bytes (chip, address, length) from an SRAM, FRAM, MRAM or EEPROM.", JtagCapabilities.ExtestDrive),
            new("memory.write", "Write and verify bytes (chip, address, hexData or workspace path) in an SRAM, FRAM, MRAM or EEPROM (requires ExtestDrive and FlashWrite).", JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite),
            new("memory.test", "Write and check a pattern and its complement (chip, address, length) in an SRAM, FRAM, MRAM or EEPROM, then restore the contents (requires ExtestDrive and FlashWrite).", JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite),
            new("atpg.run", "Generate and execute interconnect ATPG vectors (Modified Counting, True/Complement, Walking-1/0), diagnose faults, and optionally export SVF.", JtagCapabilities.ExtestDrive),
            new("atpg.discover_nets", "Zero-netlist safe walking-1/0 probing to discover JTAG-to-JTAG nets across the scan chain.", JtagCapabilities.ExtestDrive),
            new("atpg.buzz", "Safely toggle one boundary-scan pin and report all correlated pins across the scan chain.", JtagCapabilities.ExtestDrive),
            new("atpg.golden_capture", "Capture a golden board signature (read-only SAMPLE baseline, plus optional active connectivity discovery with ExtestDrive).", JtagCapabilities.ReadOnly),
            new("atpg.golden_diff", "Compare a candidate board signature against a golden board signature.", JtagCapabilities.ReadOnly),
            new("svf.parse", "Parse and validate SVF text (source) or a workspace-confined .svf file (path).", JtagCapabilities.ReadOnly),
            new("flash.program_nor", "Erase (optional), program, and readback-verify bytes in JEDEC SPI NOR flash (requires ExtestDrive and FlashWrite).", JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite),
            new("flash.program_nand", "Erase block (optional), program page, and readback-verify bytes in SPI NAND flash. Refuses a write-protected part unless unlock=true, and a block marked bad unless ignoreBadBlocks=true (requires ExtestDrive and FlashWrite).", JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite),
            new("flash.read_onfi_nand", "Read raw bytes from 8-bit parallel ONFI NAND (page, column, length, includeSpare) as hex or into a new workspace file (outPath).", JtagCapabilities.ExtestDrive),
            new("flash.erase_onfi_nand", "Erase blocks (block, count) of 8-bit parallel ONFI NAND after checking bad-block markers (requires ExtestDrive and FlashWrite).", JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite),
            new("flash.program_onfi_nand", "Erase touched blocks (optional), program and readback-verify raw data (hexData or workspace path) in 8-bit parallel ONFI NAND (requires ExtestDrive and FlashWrite).", JtagCapabilities.ExtestDrive | JtagCapabilities.FlashWrite),
            new("probe.scan", "Scan local USB buses for recognized JTAG probes (FTDI MPSSE, CH347, DirtyJTAG, Tang Primer 20K Dock).", JtagCapabilities.ReadOnly),
        ];
    }

    /// <summary>All registered commands.</summary>
    public IReadOnlyList<JtagCommandDescriptor> Descriptors { get; }

    /// <summary>The host this registry is bound to.</summary>
    public JtagHostContext Host => host;

    /// <summary>Describes the host.</summary>
    public Result<SystemInfo, JtagError> GetSystemInfo() =>
        RunValue("system.info", () => new SystemInfo(
            "JTAGForge", "0.1.0", host.ProbeEndpoint, host.GrantedCapabilities,
            Descriptors.Select(d => d.Id).ToList()));

    /// <summary>Validates a BSDL model, folding all problems into one error.</summary>
    public Result<BsdlModel, JtagError> ValidateBsdl(BsdlModel model) =>
        Run("bsdl.validate", () =>
        {
            Result<BsdlModel, IReadOnlyList<JtagError>> validated = BsdlValidator.Validate(model);
            if (validated.TryGetValue(out BsdlModel? ok, out IReadOnlyList<JtagError>? errors))
                return new Result<BsdlModel, JtagError>(ok);
            return new Result<BsdlModel, JtagError>(new JtagError.Validation(
                "bsdl", string.Join("; ", errors.Select(e => e.Message))));
        });

    /// <summary>Parses BSDL text.</summary>
    public Result<BsdlSummary, JtagError> ParseBsdlText(string bsdlText) =>
        Run("bsdl.parse", () => BsdlParser.Parse(bsdlText).Map(m => Summarize(m)));

    /// <summary>Parses a BSDL file; the path must resolve inside <see cref="JtagHostContext.WorkspaceRoot"/>.</summary>
    public Result<BsdlSummary, JtagError> ParseBsdlFile(string path) =>
        Run("bsdl.parse", () =>
            ResolveWorkspaceFile(path, "path", ".bsd", ".bsdl")
                .Bind(BsdlParser.ParseFile)
                .Map(m => Summarize(m)));

    /// <summary>Scans local USB buses for recognized JTAG probes.</summary>
    public Result<IReadOnlyList<DetectedProbe>, JtagError> ScanUsbProbes() =>
        Run("probe.scan", HardwareProbeRegistry.ScanUsbProbes);

    /// <summary>Resets the pinned probe and discovers the scan chain.</summary>
    public async ValueTask<Result<IReadOnlyList<DiscoveredDevice>, JtagError>> ScanChainAsync(CancellationToken cancellationToken = default) =>
        await RunAsync("chain.scan", async () =>
        {
            if (!(await OpenTransportAsync(cancellationToken).ConfigureAwait(false)).TryGetValue(out IBatchedJtagTransport? transport, out JtagError? openErr))
                return new Result<IReadOnlyList<DiscoveredDevice>, JtagError>(openErr);
            await using (transport.ConfigureAwait(false))
                return await new JtagChainSession(transport).DiscoverAsync(host.Catalog, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>Samples one device's boundary register (read-only; no pin is driven).</summary>
    public async ValueTask<Result<PinSampleResult, JtagError>> SamplePinsAsync(int tapIndex = 0, CancellationToken cancellationToken = default) =>
        await RunAsync("pin.sample", async () =>
        {
            if (!(await OpenTransportAsync(cancellationToken).ConfigureAwait(false)).TryGetValue(out IBatchedJtagTransport? transport, out JtagError? openErr))
                return new Result<PinSampleResult, JtagError>(openErr);
            await using (transport.ConfigureAwait(false))
            {
                Result<BsrSnapshot, JtagError> sampled = await new JtagChainSession(transport)
                    .SampleAsync(host.Chain, tapIndex, cancellationToken).ConfigureAwait(false);
                return sampled.Map(s => new PinSampleResult(tapIndex, s.Graph.Model.Entity, s.ReadAllPins()));
            }
        }).ConfigureAwait(false);

    /// <summary>Checks whether <paramref name="pin"/> may be driven.</summary>
    public Result<Unit, JtagError> CheckPinSafety(string pin) =>
        Run("pin.check_safety", () => host.SafetyPolicy.CheckCanDrive(pin));

    /// <summary>Runs hermetic Cameo-JTAG preflight.</summary>
    public Result<CameoPreflightResult, JtagError> Preflight(string source, string fileName) =>
        Run("cameo.preflight", () => CameoJtagEngine.Preflight(source, fileName, host.SafetyPolicy));

    /// <summary>
    /// Hermetically type-checks and dry-runs a Cameo-JTAG script against an ephemeral simulated virtual PCB
    /// (read-only capability: zero physical hardware side effects).
    /// <satisfies id="JF-LANG-002"/>
    /// </summary>
    public Result<CameoExecutionReport, JtagError> PreflightSimulated(
        string source,
        string fileName = "script.cameo",
        string? faultSpecs = null,
        string? fstPath = null,
        CancellationToken cancellationToken = default) =>
        Run("cameo.preflight", () =>
        {
            string? resolvedFst = null;
            if (!string.IsNullOrWhiteSpace(fstPath))
            {
                if (!ResolveWorkspaceFile(fstPath, "fstPath", ".fst").TryGetValue(out resolvedFst, out JtagError? pathErr))
                    return new Result<CameoExecutionReport, JtagError>(pathErr);
            }

            if (!BoardFault.ParseList(faultSpecs).TryGetValue(out IReadOnlyList<BoardFault>? faults, out JtagError? faultErr))
                return new Result<CameoExecutionReport, JtagError>(faultErr);

            return CameoJtagEngine.PreflightSimulated(
                source, fileName, host.SafetyPolicy, faults, resolvedFst, cancellationToken: cancellationToken,
                allowFlashWrite: (host.GrantedCapabilities & JtagCapabilities.FlashWrite) == JtagCapabilities.FlashWrite,
                modulePaths: [host.WorkspaceRoot],
                describeBoard: b => DescribeForScripts(CopperDeviceMap.FromVirtualBoard(b), b.Chain, b.TapIndex, confirm: false));
        });

    /// <summary>
    /// Type-checks and executes a Cameo-JTAG script against the startup-pinned probe (requires <see cref="JtagCapabilities.ExtestDrive"/>).
    /// <satisfies id="JF-LANG-001"/>
    /// <satisfies id="JF-CMD-001"/>
    /// <satisfies id="JF-MCP-001"/>
    /// </summary>
    public Result<CameoExecutionReport, JtagError> RunCameoScript(
        string source,
        string fileName = "script.cameo",
        string? faultSpecs = null,
        string? fstPath = null,
        CancellationToken cancellationToken = default) =>
        Run("cameo.run", () =>
        {
            string? resolvedFst = null;
            if (!string.IsNullOrWhiteSpace(fstPath))
            {
                if (!ResolveWorkspaceFile(fstPath, "fstPath", ".fst").TryGetValue(out resolvedFst, out JtagError? pathErr))
                    return new Result<CameoExecutionReport, JtagError>(pathErr);
            }

            if (!string.IsNullOrWhiteSpace(faultSpecs) && !host.IsSimulated)
                return new Result<CameoExecutionReport, JtagError>(
                    new JtagError.Validation("fault", "Fault injection is only permitted on simulated probes."));

            IBatchedJtagTransport transport;
            IReadOnlyList<ChainTap> chain;
            IReadOnlyList<BsdlModel> catalog;
            PinSafetyPolicy policy = host.SafetyPolicy;
            CameoBoard? describedBoard;

            if (host.CopperBenchFactory is not null)
            {
                if (!CreateCopperBoard(faultSpecs).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
                    return new Result<CameoExecutionReport, JtagError>(boardErr);
                transport = board.Transport;
                chain = board.Chain;
                catalog = [board.Model];
                policy = CameoAnnotationExtractor.MergeSafetyPolicy(policy, board.SafetyPolicy.Forbidden);
                describedBoard = DescribeForScripts(CopperDeviceMap.FromVirtualBoard(board), chain, board.TapIndex, confirm: false);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(faultSpecs))
                    return new Result<CameoExecutionReport, JtagError>(
                        new JtagError.Validation("fault", $"Fault injection requires a copper-bench host; pinned probe is '{host.ProbeEndpoint}'."));
                if (!OpenTransportAsync(cancellationToken).AsTask().GetAwaiter().GetResult()
                    .TryGetValue(out IBatchedJtagTransport? opened, out JtagError? openErr))
                    return new Result<CameoExecutionReport, JtagError>(openErr);
                transport = opened;
                chain = host.Chain;
                catalog = host.Catalog;
                describedBoard = host.Devices is { } devices ? DescribeForScripts(devices, chain, 0, confirm: true) : null;
            }

            try
            {
                var ctx = new CameoExecutionContext(
                    SafetyPolicy: policy,
                    GrantedCapabilities: host.GrantedCapabilities,
                    Transport: transport,
                    Chain: chain,
                    Catalog: catalog,
                    BoardName: host.ProbeEndpoint,
                    IsSimulated: host.IsSimulated,
                    FstOutputPath: resolvedFst,
                    FstScope: "cameo_jtag",
                    CancellationToken: cancellationToken,
                    ModulePaths: [host.WorkspaceRoot],
                    PinAliases: host.PinAliases,
                    Board: describedBoard);
                return CameoJtagEngine.Execute(source, fileName, ctx);
            }
            finally
            {
                transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });

    /// <summary>Authorizes and safety-checks driving <paramref name="pin"/>; emits no TCK edge.</summary>
    public Result<Unit, JtagError> PinDriveDryRun(string pin) =>
        Run("pin.drive_dryrun", () => host.SafetyPolicy.CheckCanDrive(pin));

    /// <summary>
    /// Parses a board netlist (<c>pcbforge</c>, <c>ipc356</c>, or <c>kicad</c>) and compiles the pin safety fence for <paramref name="refDes"/>.
    /// <satisfies id="JF-SAFE-002"/>
    /// </summary>
    public Result<NetlistSafetyReport, JtagError> CheckNetlistSafety(
        string format, string source, string refDes, IEnumerable<string>? extraForbidden = null) =>
        Run("netlist.safety_check", () =>
            NetlistImporters.Parse(format, source)
                .Bind(netlist => NetlistSafetyCompiler.CompilePolicy(netlist, refDes, extraForbidden)));

    /// <summary>
    /// Verifies SPI NOR flash copper connectivity without erasing or programming. Optionally exports an FST waveform inside <see cref="JtagHostContext.WorkspaceRoot"/>.
    /// <satisfies id="JF-DEV-002"/>
    /// <satisfies id="JF-OBS-002"/>
    /// </summary>
    public async ValueTask<Result<SpiNorCopperCommandResult, JtagError>> VerifySpiNorAsync(
        string? faultSpecs = null, string? fstPath = null, CancellationToken cancellationToken = default) =>
        await RunAsync("copper.verify_spi_nor", async () =>
        {
            string? resolvedFst = null;
            if (!string.IsNullOrWhiteSpace(fstPath))
            {
                if (!ResolveWorkspaceFile(fstPath, "fstPath", ".fst").TryGetValue(out resolvedFst, out JtagError? pathErr))
                    return new Result<SpiNorCopperCommandResult, JtagError>(pathErr);
            }

            BsrWaveformRecorder? recorder = resolvedFst is not null ? new BsrWaveformRecorder() : null;
            Result<SpiNorCopperReport, JtagError> verified = await WithDeviceAsync("spiNor", m => m.SpiNor, faultSpecs, async (link, chip) =>
                OpenSpi(link, chip.Pins, chip.Holds, recorder).TryGetValue(out BsdlSpiBus? bus, out JtagError? busErr)
                    ? await JedecSpiNorVerifier.VerifyAsync(bus, chip.Expectation, cancellationToken).ConfigureAwait(false)
                    : busErr, cancellationToken).ConfigureAwait(false);
            if (!verified.TryGetValue(out SpiNorCopperReport? report, out JtagError? verifyErr))
                return new Result<SpiNorCopperCommandResult, JtagError>(verifyErr);

            if (recorder is null)
                return new Result<SpiNorCopperCommandResult, JtagError>(new SpiNorCopperCommandResult(report, null));

            if (!recorder.Export(resolvedFst!, "spi_nor").TryGetValue(out FstExportSummary? summary, out JtagError? exportErr))
                return new Result<SpiNorCopperCommandResult, JtagError>(exportErr);

            return new Result<SpiNorCopperCommandResult, JtagError>(new SpiNorCopperCommandResult(report, summary));
        }).ConfigureAwait(false);

    /// <summary>
    /// Verifies SPI NAND flash copper connectivity (reset, JEDEC ID, status) without erasing or programming.
    /// <satisfies id="JF-DEV-002"/>
    /// </summary>
    public async ValueTask<Result<SpiNandCopperReport, JtagError>> VerifySpiNandAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("copper.verify_spi_nand", () => WithDeviceAsync("spiNand", m => m.SpiNand, faultSpecs, async (link, chip) =>
            OpenSpi(link, chip.Pins, chip.Holds).TryGetValue(out BsdlSpiBus? bus, out JtagError? busErr)
                ? await SpiNandVerifier.VerifyAsync(bus, chip.Expectation, cancellationToken).ConfigureAwait(false)
                : busErr, cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Verifies 8-bit parallel ONFI NAND copper connectivity (reset, R/B#, ONFI signature, ID, status, CRC-16) without writing.
    /// <satisfies id="JF-DEV-003"/>
    /// </summary>
    public async ValueTask<Result<OnfiNandCopperReport, JtagError>> VerifyOnfiNandAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("copper.verify_onfi_nand", () => WithDeviceAsync("onfiNand", m => m.OnfiNand, faultSpecs, async (link, chip) =>
            OpenNand(link, chip.Pins, chip.Holds).TryGetValue(out BsdlNand8Bus? bus, out JtagError? busErr)
                ? await OnfiNand8Verifier.VerifyAsync(bus, chip.Expectation, cancellationToken).ConfigureAwait(false)
                : busErr, cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Scans the I2C bus for acknowledging devices and verifies idle SCL/SDA pull-ups.
    /// <satisfies id="JF-DEV-001"/>
    /// </summary>
    public async ValueTask<Result<I2cScanReport, JtagError>> ScanI2cAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("copper.scan_i2c", () => WithDeviceAsync("i2c", m => m.I2c, faultSpecs, async (link, chip) =>
            BsdlI2cBus.Create(link.Session, link.Chain, link.TapIndex, chip.Pins, host.SafetyPolicy, chip.Holds).TryGetValue(out BsdlI2cBus? bus, out JtagError? busErr)
                ? await I2cBusScanner.ScanAsync(bus, I2cBusScanner.DefaultAddresses, chip.Expectation, cancellationToken).ConfigureAwait(false)
                : busErr, cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Checks every described chip (or only <paramref name="chip"/>) without changing stored data or outputs. A faulty chip is
    /// reported in the result and the rest are still checked; only a probe or configuration problem is an error.
    /// <satisfies id="JF-DEV-005"/>
    /// </summary>
    public async ValueTask<Result<CopperCheckReport, JtagError>> CheckAllChipsAsync(
        string? chip = null, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("copper.check_all", () => WithDeviceAsync("chips", m => m, faultSpecs, async (link, map) =>
            (await CheckChipsAsync(link, map, chip, cancellationToken).ConfigureAwait(false)).Map(results =>
            {
                int Count(ChipCheckOutcome outcome) => results.Count(r => r.Outcome == outcome);
                return new CopperCheckReport(
                    Count(ChipCheckOutcome.Pass), Count(ChipCheckOutcome.Fail), Count(ChipCheckOutcome.Inconclusive), Count(ChipCheckOutcome.NotTested), results);
            }), cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Makes the described chips available to a script, with the script's own fence applied to every check.
    /// <satisfies id="JF-LANG-003"/>
    /// </summary>
    private CameoBoard DescribeForScripts(CopperDeviceMap map, IReadOnlyList<ChainTap> chain, int tapIndex, bool confirm)
    {
        var chips = new List<CameoBoardChip>();
        if (map.SpiNor is { } nor)
            chips.Add(new("spiNor", "spiNor", nor.Pins.ChipSelectN, nor.Holds, Spi: nor.Pins));
        if (map.SpiNand is { } nand)
            chips.Add(new("spiNand", "spiNand", nand.Pins.ChipSelectN, nand.Holds, Spi: nand.Pins));
        if (map.OnfiNand is { } onfi)
            chips.Add(new("onfiNand", "onfiNand", onfi.Pins.CeN, onfi.Holds, Nand: onfi.Pins));
        if (map.I2c is { } i2c)
            chips.Add(new("i2c", "i2c", null, i2c.Holds, I2c: i2c.Pins));
        chips.AddRange(map.Chips.Select(c => new CameoBoardChip(
            c.Spec.Name, JsonNamingPolicy.CamelCase.ConvertName(c.Spec.Kind.ToString()), c.Select, c.Holds, c.Spec.SizeBytes, c.Spec.PageBytes, c.Address,
            Spi: c.Pins, I2c: c.Address is null ? null : map.I2c?.Pins, Parallel: c.Parallel)));
        return new CameoBoard(chips, tapIndex,
            (session, policy, chip, ct) => CheckChipsAsync(new DeviceLink(session, chain, tapIndex, policy), map, chip, ct),
            confirm ? ConfirmChainAsync : null);
    }

    private async ValueTask<Result<IReadOnlyList<ChipIntegrityResult>, JtagError>> CheckChipsAsync(
        DeviceLink link, CopperDeviceMap map, string? chip, CancellationToken cancellationToken)
    {
        var checks = new List<(string Name, Func<ValueTask<Result<ChipIntegrityResult, JtagError>>> Run)>();
        if (map.SpiNor is { } nor)
        {
            checks.Add(("spiNor", async () => ToResult("spiNor", OpenSpi(link, nor.Pins, nor.Holds).TryGetValue(out BsdlSpiBus? bus, out JtagError? e)
                ? await JedecSpiNorVerifier.VerifyAsync(bus, nor.Expectation, cancellationToken).ConfigureAwait(false) : e,
                r => [new("ID", $"{r.ManufacturerId:X2}{r.MemoryType:X2}{r.CapacityCode:X2}"), new("status", $"{r.StatusRegister:X2}")])));
        }

        if (map.SpiNand is { } nand)
        {
            checks.Add(("spiNand", async () => ToResult("spiNand", OpenSpi(link, nand.Pins, nand.Holds).TryGetValue(out BsdlSpiBus? bus, out JtagError? e)
                ? await SpiNandVerifier.VerifyAsync(bus, nand.Expectation, cancellationToken).ConfigureAwait(false) : e,
                r => [new("ID", $"{r.ManufacturerId:X2}{r.DeviceId:X2}"), new("status", $"{r.StatusFeature:X2}")])));
        }

        if (map.OnfiNand is { } onfi)
        {
            checks.Add(("onfiNand", async () => ToResult("onfiNand", OpenNand(link, onfi.Pins, onfi.Holds).TryGetValue(out BsdlNand8Bus? bus, out JtagError? e)
                ? await OnfiNand8Verifier.VerifyAsync(bus, onfi.Expectation, cancellationToken).ConfigureAwait(false) : e, _ => [])));
        }

        if (map.I2c is { } i2c)
        {
            checks.Add(("i2c", async () => ToResult("i2c", OpenI2c(link, i2c.Pins, i2c.Holds).TryGetValue(out BsdlI2cBus? bus, out JtagError? e)
                ? await I2cBusScanner.ScanAsync(bus, I2cBusScanner.DefaultAddresses, i2c.Expectation, cancellationToken).ConfigureAwait(false) : e,
                r => [new("acknowledging addresses", string.Join(' ', r.FoundAddresses.Select(a => $"{a:X2}")))])));
        }

        foreach (ChipWiring c in map.Chips)
            checks.Add((c.Spec.Name, () => CheckChipAsync(link, map, c, cancellationToken)));

        if (!string.IsNullOrWhiteSpace(chip))
        {
            string names = string.Join(", ", checks.Select(c => c.Name));
            checks.RemoveAll(c => !string.Equals(c.Name, chip.Trim(), StringComparison.OrdinalIgnoreCase));
            if (checks.Count == 0)
                return new JtagError.Validation("chip", $"No chip is named '{chip}'. Described chips: {names}.");
        }

        if (checks.Count == 0)
            return new JtagError.Validation("board", "The board file's devices section describes no chips.");

        var results = new List<ChipIntegrityResult>();
        foreach ((_, Func<ValueTask<Result<ChipIntegrityResult, JtagError>>> run) in checks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!(await run().ConfigureAwait(false)).TryGetValue(out ChipIntegrityResult? result, out JtagError? error))
                return error;
            results.Add(result);
        }

        return results;
    }

    /// <summary>
    /// Reads an SPI, I2C or parallel SRAM, FRAM, MRAM or EEPROM.
    /// <satisfies id="JF-DEV-005"/>
    /// </summary>
    public async ValueTask<Result<MemoryReadReport, JtagError>> ReadMemoryAsync(
        string chip, uint address, int length, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("memory.read", () => MemoryAsync(chip, faultSpecs, async memory =>
            (await memory.ReadAsync(address, length, cancellationToken).ConfigureAwait(false))
                .Map(data => new MemoryReadReport(chip.Trim(), address, Convert.ToHexString(data))), cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Writes and verifies an SPI, I2C or parallel SRAM, FRAM, MRAM or EEPROM.
    /// Requires both <see cref="JtagCapabilities.ExtestDrive"/> and <see cref="JtagCapabilities.FlashWrite"/>.
    /// <satisfies id="JF-DEV-005"/>
    /// </summary>
    public async ValueTask<Result<MemoryWriteReport, JtagError>> WriteMemoryAsync(
        string chip, uint address, byte[] data, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("memory.write", () => MemoryAsync(chip, faultSpecs, memory =>
            memory.WriteAndVerifyAsync(address, data, cancellationToken), cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Tests part of an SPI, I2C or parallel SRAM, FRAM, MRAM or EEPROM by writing patterns, then restores its contents.
    /// Requires both <see cref="JtagCapabilities.ExtestDrive"/> and <see cref="JtagCapabilities.FlashWrite"/>.
    /// <satisfies id="JF-DEV-005"/>
    /// </summary>
    public async ValueTask<Result<MemoryTestReport, JtagError>> TestMemoryAsync(
        string chip, uint address = 0, int length = 32, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("memory.test", () => MemoryAsync(chip, faultSpecs, memory =>
            memory.TestAsync(address, length, cancellationToken), cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Compiles and runs interconnect ATPG against the pinned interconnect bench, diagnoses faults, and optionally exports SVF.
    /// <satisfies id="JF-ATPG-001"/>
    /// <satisfies id="JF-ATPG-003"/>
    /// </summary>
    public async ValueTask<Result<AtpgRunCommandResult, JtagError>> RunInterconnectAtpgAsync(
        InterconnectAlgorithm algorithm = InterconnectAlgorithm.TrueComplement,
        string? faultSpecs = null,
        string? svfOutputPath = null,
        CancellationToken cancellationToken = default) =>
        await RunAsync("atpg.run", async () =>
        {
            string? resolvedSvf = null;
            if (!string.IsNullOrWhiteSpace(svfOutputPath))
            {
                if (!ResolveWorkspaceFile(svfOutputPath, "svfOut", ".svf").TryGetValue(out resolvedSvf, out JtagError? pathErr))
                    return new Result<AtpgRunCommandResult, JtagError>(pathErr);
            }

            if (!CreateInterconnectBoard(faultSpecs).TryGetValue(out VirtualInterconnectBoard? board, out JtagError? boardErr))
                return new Result<AtpgRunCommandResult, JtagError>(boardErr);

            IReadOnlyDictionary<int, PinSafetyPolicy> policies = BuildPolicies(board.Chain, board.SafetyPolicy);
            if (!InterconnectVectorGenerator.BuildPlan(board.Chain, board.Netlist, policies, algorithm)
                .TryGetValue(out InterconnectTestPlan? plan, out JtagError? planErr))
                return new Result<AtpgRunCommandResult, JtagError>(planErr);

            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            if (!(await InterconnectFaultDiagnoser.RunAsync(session, board.Chain, plan, policies, cancellationToken).ConfigureAwait(false))
                .TryGetValue(out InterconnectTestReport? report, out JtagError? runErr))
                return new Result<AtpgRunCommandResult, JtagError>(runErr);

            int? exportedCommands = null;
            if (resolvedSvf is not null)
            {
                if (!SvfCodec.ExportInterconnectPlan(board.Chain, plan).TryGetValue(out SvfDocument? svfDoc, out JtagError? svfErr))
                    return new Result<AtpgRunCommandResult, JtagError>(svfErr);
                try
                {
                    string? dir = Path.GetDirectoryName(resolvedSvf);
                    if (dir is not null)
                        Directory.CreateDirectory(dir);
                    File.WriteAllText(resolvedSvf, SvfCodec.Export(svfDoc));
                    exportedCommands = svfDoc.Commands.Count;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new Result<AtpgRunCommandResult, JtagError>(new JtagError.Validation("svfOut", $"Could not write SVF file: {ex.Message}"));
                }
            }

            return new Result<AtpgRunCommandResult, JtagError>(new AtpgRunCommandResult(report, resolvedSvf, exportedCommands));
        }).ConfigureAwait(false);

    /// <summary>
    /// Discovers JTAG-to-JTAG nets in zero-netlist mode using safe walking-1/0 probing.
    /// <satisfies id="JF-ATPG-002"/>
    /// </summary>
    public async ValueTask<Result<DiscoveredNetlistReport, JtagError>> DiscoverNetsAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("atpg.discover_nets", async () =>
        {
            if (!CreateInterconnectBoard(faultSpecs).TryGetValue(out VirtualInterconnectBoard? board, out JtagError? boardErr))
                return new Result<DiscoveredNetlistReport, JtagError>(boardErr);

            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            return await ZeroNetlistToolkit.DiscoverNetsAsync(session, board.Chain, BuildPolicies(board.Chain, board.SafetyPolicy), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// Safely toggles one boundary-scan pin and reports all correlated pins across the scan chain.
    /// <satisfies id="JF-ATPG-002"/>
    /// </summary>
    public async ValueTask<Result<PinBuzzReport, JtagError>> BuzzPinAsync(
        int tapIndex, string pin, int cycles = 4, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("atpg.buzz", async () =>
        {
            if (!CreateInterconnectBoard(faultSpecs).TryGetValue(out VirtualInterconnectBoard? board, out JtagError? boardErr))
                return new Result<PinBuzzReport, JtagError>(boardErr);

            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            return await ZeroNetlistToolkit.BuzzPinAsync(session, board.Chain, tapIndex, pin, cycles, BuildPolicies(board.Chain, board.SafetyPolicy), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// Captures a golden board signature (read-only SAMPLE baseline, plus optional connectivity discovery requiring <see cref="JtagCapabilities.ExtestDrive"/>).
    /// <satisfies id="JF-ATPG-002"/>
    /// </summary>
    public async ValueTask<Result<GoldenBoardSignature, JtagError>> CaptureGoldenSignatureAsync(
        bool includeConnectivity = false, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("atpg.golden_capture", async () =>
        {
            if (includeConnectivity && (host.GrantedCapabilities & JtagCapabilities.ExtestDrive) != JtagCapabilities.ExtestDrive)
            {
                return new Result<GoldenBoardSignature, JtagError>(new JtagError.Unauthorized(
                    JtagCapabilities.ExtestDrive.ToString(),
                    "Capturing active connectivity in golden_capture requires capability ExtestDrive, which was not granted at startup."));
            }

            if (host.InterconnectBenchFactory is not null)
            {
                if (!CreateInterconnectBoard(faultSpecs).TryGetValue(out VirtualInterconnectBoard? board, out JtagError? boardErr))
                    return new Result<GoldenBoardSignature, JtagError>(boardErr);

                await using var transport = board.Transport;
                var session = new JtagChainSession(transport);
                return await ZeroNetlistToolkit.CaptureGoldenSignatureAsync(
                    session, board.Chain, BuildPolicies(board.Chain, board.SafetyPolicy), host.ProbeEndpoint, includeConnectivity, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(faultSpecs))
                return new Result<GoldenBoardSignature, JtagError>(new JtagError.Validation("fault", "Fault injection requires an interconnect-bench host."));

            await using IBatchedJtagTransport hostTransport = host.TransportFactory();
            var hostSession = new JtagChainSession(hostTransport);
            return await ZeroNetlistToolkit.CaptureGoldenSignatureAsync(
                hostSession, host.Chain, BuildPolicies(host.Chain, host.SafetyPolicy), host.ProbeEndpoint, includeConnectivity, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>Compares a candidate board signature against a golden board signature.</summary>
    public Result<GoldenDiffReport, JtagError> DiffGoldenSignatures(GoldenBoardSignature golden, GoldenBoardSignature candidate) =>
        RunValue("atpg.golden_diff", () => ZeroNetlistToolkit.DiffGoldenSignatures(golden, candidate));

    /// <summary>Parses and summarizes SVF text.</summary>
    public Result<SvfSummary, JtagError> ParseSvfText(string svfText) =>
        Run("svf.parse", () => SvfCodec.Parse(svfText).Map(SvfCodec.Summarize));

    /// <summary>Parses and summarizes a workspace-confined <c>.svf</c> file.</summary>
    public Result<SvfSummary, JtagError> ParseSvfFile(string path) =>
        Run("svf.parse", () => ResolveWorkspaceFile(path, "path", ".svf").Bind(SvfCodec.ParseFile).Map(SvfCodec.Summarize));

    /// <summary>
    /// Erases (optional), programs, and readback-verifies bytes in JEDEC SPI NOR flash.
    /// Requires both <see cref="JtagCapabilities.ExtestDrive"/> and <see cref="JtagCapabilities.FlashWrite"/>.
    /// <satisfies id="JF-DEV-002"/>
    /// <satisfies id="JF-MCP-001"/>
    /// </summary>
    public async ValueTask<Result<SpiNorProgramReport, JtagError>> ProgramSpiNorAsync(
        uint address, byte[] data, bool eraseSectors = true, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("flash.program_nor", () => WithDeviceAsync("spiNor", m => m.SpiNor, faultSpecs, async (link, chip) =>
            OpenSpi(link, chip.Pins, chip.Holds).TryGetValue(out BsdlSpiBus? bus, out JtagError? busErr)
                ? await SpiNorProgrammer.ProgramAndVerifyAsync(bus, address, data, eraseSectors, cancellationToken).ConfigureAwait(false)
                : busErr, cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Erases block (optional), programs a page, and readback-verifies bytes in SPI NAND flash.
    /// Refuses a write-protected part unless <paramref name="unlock"/> is set, and a block marked bad unless <paramref name="ignoreBadBlocks"/> is set.
    /// Requires both <see cref="JtagCapabilities.ExtestDrive"/> and <see cref="JtagCapabilities.FlashWrite"/>.
    /// <satisfies id="JF-DEV-002"/>
    /// <satisfies id="JF-DEV-006"/>
    /// <satisfies id="JF-MCP-001"/>
    /// </summary>
    public async ValueTask<Result<SpiNandProgramReport, JtagError>> ProgramSpiNandPageAsync(
        uint pageAddress, ushort columnAddress, byte[] data, bool eraseBlock = true, bool unlock = false, bool ignoreBadBlocks = false,
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("flash.program_nand", () => WithDeviceAsync("spiNand", m => m.SpiNand, faultSpecs, async (link, chip) =>
            OpenSpi(link, chip.Pins, chip.Holds).TryGetValue(out BsdlSpiBus? bus, out JtagError? busErr)
                ? await SpiNandProgrammer.ProgramPageAndVerifyAsync(bus, pageAddress, columnAddress, data, eraseBlock, unlock, ignoreBadBlocks, cancellationToken).ConfigureAwait(false)
                : busErr, cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Reads raw bytes from parallel ONFI NAND. The array is not changed, so only <see cref="JtagCapabilities.ExtestDrive"/> is needed.
    /// <satisfies id="JF-DEV-004"/>
    /// </summary>
    public async ValueTask<Result<OnfiNandReadReport, JtagError>> ReadOnfiNandAsync(
        long page, int column, int length, bool includeSpare = false, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("flash.read_onfi_nand", () => OnfiAsync(faultSpecs, bus =>
            OnfiNand8Programmer.ReadAsync(bus, page, column, length, includeSpare, cancellationToken), cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Erases parallel ONFI NAND blocks, refusing blocks marked bad unless <paramref name="ignoreBadBlocks"/> is set.
    /// Requires both <see cref="JtagCapabilities.ExtestDrive"/> and <see cref="JtagCapabilities.FlashWrite"/>.
    /// <satisfies id="JF-DEV-004"/>
    /// </summary>
    public async ValueTask<Result<OnfiNandEraseReport, JtagError>> EraseOnfiNandAsync(
        long firstBlock, int count = 1, bool ignoreBadBlocks = false, string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("flash.erase_onfi_nand", () => OnfiAsync(faultSpecs, bus =>
            OnfiNand8Programmer.EraseBlocksAsync(bus, firstBlock, count, ignoreBadBlocks, cancellationToken), cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Erases touched blocks (optional), programs and readback-verifies raw data in parallel ONFI NAND.
    /// Requires both <see cref="JtagCapabilities.ExtestDrive"/> and <see cref="JtagCapabilities.FlashWrite"/>.
    /// <satisfies id="JF-DEV-004"/>
    /// </summary>
    public async ValueTask<Result<OnfiNandProgramReport, JtagError>> ProgramOnfiNandAsync(
        long page, int column, byte[] data, bool includeSpare = false, bool eraseBlocks = true, bool ignoreBadBlocks = false,
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("flash.program_onfi_nand", () => OnfiAsync(faultSpecs, bus =>
            OnfiNand8Programmer.ProgramAndVerifyAsync(bus, page, column, data, includeSpare, eraseBlocks, ignoreBadBlocks, cancellationToken), cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Invokes a command by identifier with string arguments and returns its JSON payload.
    /// Synchronous convenience wrapper over <see cref="InvokeAsync"/>.
    /// </summary>
    public Result<string, JtagError> Invoke(string commandId, IReadOnlyDictionary<string, string> args) =>
        InvokeAsync(commandId, args, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Invokes a command by identifier with string arguments and returns its JSON payload.
    /// Adapters (CLI, MCP) use this single entry point.
    /// </summary>
    public async ValueTask<Result<string, JtagError>> InvokeAsync(
        string commandId, IReadOnlyDictionary<string, string> args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        ArgumentNullException.ThrowIfNull(args);

        switch (commandId)
        {
            case "system.info":
                return ToJson(GetSystemInfo());
            case "pin.check_safety":
                return TryArg(args, "pin", out string pin, out JtagError? e1) ? ToJson(CheckPinSafety(pin)) : e1;
            case "pin.drive_dryrun":
                return TryArg(args, "pin", out string pin2, out JtagError? e2) ? ToJson(PinDriveDryRun(pin2)) : e2;
            case "cameo.preflight":
            {
                if (!TryArg(args, "source", out string source, out JtagError? e3)) return e3;
                args.TryGetValue("fileName", out string? fileName);
                if (args.TryGetValue("simulate", out string? sim) && sim.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    args.TryGetValue("fault", out string? fault);
                    args.TryGetValue("fstPath", out string? fstPath);
                    return ToJson(PreflightSimulated(source, fileName ?? "script.cameo", fault, fstPath, cancellationToken));
                }

                return ToJson(Preflight(source, fileName ?? "script.cameo"));
            }

            case "cameo.run":
            {
                if (!TryArg(args, "source", out string source, out JtagError? eRun)) return eRun;
                args.TryGetValue("fileName", out string? fileName);
                args.TryGetValue("fault", out string? fault);
                args.TryGetValue("fstPath", out string? fstPath);
                return ToJson(RunCameoScript(source, fileName ?? "script.cameo", fault, fstPath, cancellationToken));
            }
            case "bsdl.parse":
                if (args.TryGetValue("source", out string? bsdlText) && !string.IsNullOrWhiteSpace(bsdlText))
                    return ToJson(ParseBsdlText(bsdlText));
                return TryArg(args, "path", out string bsdlPath, out JtagError? e5) ? ToJson(ParseBsdlFile(bsdlPath)) : e5;
            case "chain.scan":
                return ToJson(await ScanChainAsync(cancellationToken).ConfigureAwait(false));
            case "pin.sample":
            {
                int tap = 0;
                if (args.TryGetValue("tap", out string? tapText) && !int.TryParse(tapText, out tap))
                    return new JtagError.Validation("tap", $"Argument 'tap' must be an integer, got '{tapText}'.");
                return ToJson(await SamplePinsAsync(tap, cancellationToken).ConfigureAwait(false));
            }

            case "bsdl.validate":
                if (!TryArg(args, "model", out string json, out JtagError? e4)) return e4;
                BsdlModel? model;
                try
                {
                    model = JsonSerializer.Deserialize<BsdlModel>(json, JsonOptions);
                }
                catch (JsonException ex)
                {
                    return new JtagError.Validation("model", $"Invalid BSDL model JSON: {ex.Message}");
                }

                return model is null
                    ? new JtagError.Validation("model", "BSDL model JSON was empty.")
                    : ToJson(ValidateBsdl(model));
            case "netlist.safety_check":
            {
                if (!TryArg(args, "format", out string format, out JtagError? eFmt)) return eFmt;
                if (!TryArg(args, "source", out string netSource, out JtagError? eSrc)) return eSrc;
                if (!TryArg(args, "refdes", out string refDes, out JtagError? eRef)) return eRef;
                IEnumerable<string>? extra = args.TryGetValue("extraForbidden", out string? extraText) && !string.IsNullOrWhiteSpace(extraText)
                    ? extraText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : null;
                return ToJson(CheckNetlistSafety(format, netSource, refDes, extra));
            }

            case "copper.verify_spi_nor":
            {
                args.TryGetValue("fault", out string? fault);
                args.TryGetValue("fstPath", out string? fstPath);
                return ToJson(await VerifySpiNorAsync(fault, fstPath, cancellationToken).ConfigureAwait(false));
            }

            case "copper.verify_spi_nand":
            {
                args.TryGetValue("fault", out string? fault);
                return ToJson(await VerifySpiNandAsync(fault, cancellationToken).ConfigureAwait(false));
            }

            case "copper.verify_onfi_nand":
            {
                args.TryGetValue("fault", out string? fault);
                return ToJson(await VerifyOnfiNandAsync(fault, cancellationToken).ConfigureAwait(false));
            }

            case "copper.scan_i2c":
            {
                args.TryGetValue("fault", out string? fault);
                return ToJson(await ScanI2cAsync(fault, cancellationToken).ConfigureAwait(false));
            }

            case "copper.check_all":
                return ToJson(await CheckAllChipsAsync(args.GetValueOrDefault("chip"), args.GetValueOrDefault("fault"), cancellationToken).ConfigureAwait(false));

            case "memory.read":
            {
                if (!TryArg(args, "chip", out string chip, out JtagError? eChip)) return eChip;
                if (!TryNumber(args, "address", 0, out uint address, out JtagError? eAddr)) return eAddr;
                if (!TryNumber(args, "length", null, out uint length, out JtagError? eLen)) return eLen;
                return ToJson(await ReadMemoryAsync(chip, address, (int)length, args.GetValueOrDefault("fault"), cancellationToken).ConfigureAwait(false));
            }

            case "memory.write":
            {
                if (!TryArg(args, "chip", out string chip, out JtagError? eChip)) return eChip;
                if (!TryNumber(args, "address", null, out uint address, out JtagError? eAddr)) return eAddr;
                Authorized(commandId, out JtagError? denied); // Before reading any file on the caller's behalf.
                if (denied is not null) return denied;
                if (!ReadPayload(args).TryGetValue(out byte[]? payload, out JtagError? payloadErr)) return payloadErr;
                return ToJson(await WriteMemoryAsync(chip, address, payload, args.GetValueOrDefault("fault"), cancellationToken).ConfigureAwait(false));
            }

            case "memory.test":
            {
                if (!TryArg(args, "chip", out string chip, out JtagError? eChip)) return eChip;
                if (!TryNumber(args, "address", 0, out uint address, out JtagError? eAddr)) return eAddr;
                if (!TryNumber(args, "length", 32, out uint length, out JtagError? eLen)) return eLen;
                return ToJson(await TestMemoryAsync(chip, address, (int)length, args.GetValueOrDefault("fault"), cancellationToken).ConfigureAwait(false));
            }

            case "atpg.run":
            {
                InterconnectAlgorithm alg = InterconnectAlgorithm.TrueComplement;
                if (args.TryGetValue("algorithm", out string? algText) && !string.IsNullOrWhiteSpace(algText))
                {
                    if (!TryParseAlgorithm(algText, out alg))
                        return new JtagError.Validation("algorithm", $"Unknown algorithm '{algText}'. Use modified_counting, true_complement, walking1, or walking0.");
                }

                args.TryGetValue("fault", out string? fault);
                args.TryGetValue("svfOut", out string? svfOut);
                return ToJson(await RunInterconnectAtpgAsync(alg, fault, svfOut, cancellationToken).ConfigureAwait(false));
            }

            case "atpg.discover_nets":
            {
                args.TryGetValue("fault", out string? fault);
                return ToJson(await DiscoverNetsAsync(fault, cancellationToken).ConfigureAwait(false));
            }

            case "atpg.buzz":
            {
                if (!TryArg(args, "pin", out string buzzPin, out JtagError? ePin)) return ePin;
                int buzzTap = 0;
                if (args.TryGetValue("tap", out string? tapStr) && !int.TryParse(tapStr, out buzzTap))
                    return new JtagError.Validation("tap", $"Argument 'tap' must be an integer, got '{tapStr}'.");
                int cycles = 4;
                if (args.TryGetValue("cycles", out string? cycStr) && !int.TryParse(cycStr, out cycles))
                    return new JtagError.Validation("cycles", $"Argument 'cycles' must be an integer, got '{cycStr}'.");
                args.TryGetValue("fault", out string? fault);
                return ToJson(await BuzzPinAsync(buzzTap, buzzPin, cycles, fault, cancellationToken).ConfigureAwait(false));
            }

            case "atpg.golden_capture":
            {
                bool includeConn = args.TryGetValue("includeConnectivity", out string? inc)
                    && inc.Equals("true", StringComparison.OrdinalIgnoreCase);
                args.TryGetValue("fault", out string? fault);
                return ToJson(await CaptureGoldenSignatureAsync(includeConn, fault, cancellationToken).ConfigureAwait(false));
            }

            case "atpg.golden_diff":
            {
                if (!TryArg(args, "golden", out string goldenJson, out JtagError? eG)) return eG;
                if (!TryArg(args, "candidate", out string candJson, out JtagError? eC)) return eC;
                GoldenBoardSignature? golden;
                GoldenBoardSignature? cand;
                try
                {
                    golden = JsonSerializer.Deserialize<GoldenBoardSignature>(goldenJson, JsonOptions);
                    cand = JsonSerializer.Deserialize<GoldenBoardSignature>(candJson, JsonOptions);
                }
                catch (JsonException ex)
                {
                    return new JtagError.Validation("signature", $"Invalid golden signature JSON: {ex.Message}");
                }

                if (golden is null || cand is null)
                    return new JtagError.Validation("signature", "Both golden and candidate signatures must be non-empty JSON.");
                return ToJson(DiffGoldenSignatures(golden, cand));
            }

            case "svf.parse":
            {
                if (args.TryGetValue("source", out string? svfSource) && !string.IsNullOrWhiteSpace(svfSource))
                    return ToJson(ParseSvfText(svfSource));
                return TryArg(args, "path", out string svfPath, out JtagError? eSvf) ? ToJson(ParseSvfFile(svfPath)) : eSvf;
            }

            case "flash.program_nor":
            {
                if (!TryArg(args, "address", out string addrStr, out JtagError? eAddr)) return eAddr;
                if (!TryParseUInt(addrStr, out uint addr))
                    return new JtagError.Validation("address", $"Invalid address '{addrStr}'. Use decimal or 0x hex.");
                if (!TryArg(args, "hexData", out string hexStr, out JtagError? eHex)) return eHex;
                if (!TryParseHexBytes(hexStr).TryGetValue(out byte[]? payload, out JtagError? hexErr)) return hexErr;
                bool erase = !args.TryGetValue("erase", out string? eraseStr) || !eraseStr.Equals("false", StringComparison.OrdinalIgnoreCase);
                args.TryGetValue("fault", out string? fault);
                return ToJson(await ProgramSpiNorAsync(addr, payload, erase, fault, cancellationToken).ConfigureAwait(false));
            }

            case "flash.program_nand":
            {
                if (!TryArg(args, "page", out string pageStr, out JtagError? ePage)) return ePage;
                if (!TryParseUInt(pageStr, out uint page))
                    return new JtagError.Validation("page", $"Invalid page address '{pageStr}'.");
                ushort col = 0;
                if (args.TryGetValue("column", out string? colStr) && !string.IsNullOrWhiteSpace(colStr))
                {
                    if (!TryParseUInt(colStr, out uint colVal) || colVal > ushort.MaxValue)
                        return new JtagError.Validation("column", $"Invalid column offset '{colStr}'.");
                    col = (ushort)colVal;
                }

                if (!TryArg(args, "hexData", out string hexStr, out JtagError? eHex)) return eHex;
                if (!TryParseHexBytes(hexStr).TryGetValue(out byte[]? payload, out JtagError? hexErr)) return hexErr;
                bool erase = !args.TryGetValue("erase", out string? eraseStr) || !eraseStr.Equals("false", StringComparison.OrdinalIgnoreCase);
                args.TryGetValue("fault", out string? fault);
                return ToJson(await ProgramSpiNandPageAsync(page, col, payload, erase,
                    Flag(args, "unlock"), Flag(args, "ignoreBadBlocks"), fault, cancellationToken).ConfigureAwait(false));
            }

            case "flash.read_onfi_nand":
            {
                if (!TryNumber(args, "page", null, out uint page, out JtagError? ePage)) return ePage;
                if (!TryNumber(args, "column", 0, out uint column, out JtagError? eCol)) return eCol;
                if (!TryNumber(args, "length", null, out uint length, out JtagError? eLen)) return eLen;
                args.TryGetValue("fault", out string? fault);
                return await ReadOnfiNandToJsonAsync(page, (int)column, (int)length, Flag(args, "includeSpare"),
                    args.GetValueOrDefault("outPath"), fault, cancellationToken).ConfigureAwait(false);
            }

            case "flash.erase_onfi_nand":
            {
                if (!TryNumber(args, "block", null, out uint block, out JtagError? eBlock)) return eBlock;
                if (!TryNumber(args, "count", 1, out uint count, out JtagError? eCount)) return eCount;
                args.TryGetValue("fault", out string? fault);
                return ToJson(await EraseOnfiNandAsync(block, (int)count, Flag(args, "ignoreBadBlocks"), fault, cancellationToken).ConfigureAwait(false));
            }

            case "flash.program_onfi_nand":
            {
                if (!TryNumber(args, "page", null, out uint page, out JtagError? ePage)) return ePage;
                if (!TryNumber(args, "column", 0, out uint column, out JtagError? eCol)) return eCol;
                Authorized(commandId, out JtagError? denied); // Before reading any file on the caller's behalf.
                if (denied is not null) return denied;
                if (!ReadPayload(args).TryGetValue(out byte[]? payload, out JtagError? payloadErr)) return payloadErr;
                bool erase = !args.TryGetValue("erase", out string? eraseStr) || !eraseStr.Equals("false", StringComparison.OrdinalIgnoreCase);
                args.TryGetValue("fault", out string? fault);
                return ToJson(await ProgramOnfiNandAsync(page, (int)column, payload, Flag(args, "includeSpare"), erase,
                    Flag(args, "ignoreBadBlocks"), fault, cancellationToken).ConfigureAwait(false));
            }

            case "probe.scan":
                return ToJson(ScanUsbProbes());

            default:
                return new JtagError.Validation("command", $"Unknown command '{commandId}'.");
        }
    }

    private Result<string, JtagError> ResolveWorkspaceFile(string path, string argName, params string[] allowedExtensions)
    {
        string root = Path.GetFullPath(host.WorkspaceRoot);
        string full;
        try
        {
            full = Path.GetFullPath(path, root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new JtagError.Validation(argName, $"Invalid path: {ex.Message}");
        }

        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            return new JtagError.Validation(argName, "Path is outside the workspace root.");

        string ext = Path.GetExtension(full);
        if (!allowedExtensions.Any(a => ext.Equals(a, StringComparison.OrdinalIgnoreCase)))
            return new JtagError.Validation(argName, $"Only {string.Join(", ", allowedExtensions)} files are allowed.");

        return full;
    }

    private ValueTask<Result<IBatchedJtagTransport, JtagError>> OpenTransportAsync(CancellationToken ct) =>
        host.AsyncTransportFactory is not null
            ? host.AsyncTransportFactory(ct)
            : ValueTask.FromResult(new Result<IBatchedJtagTransport, JtagError>(host.TransportFactory()));

    /// <summary>An open connection to the scanned device that external chips hang off.</summary>
    private sealed record class DeviceLink(JtagChainSession Session, IReadOnlyList<ChainTap> Chain, int TapIndex, PinSafetyPolicy Policy);

    private Result<BsdlSpiBus, JtagError> OpenSpi(
        DeviceLink link, SpiPinMap pins, IReadOnlyDictionary<string, bool> holds, BsrWaveformRecorder? recorder = null) =>
        BsdlSpiBus.Create(link.Session, link.Chain, link.TapIndex, pins, link.Policy, recorder, holds);

    private Result<BsdlNand8Bus, JtagError> OpenNand(DeviceLink link, Nand8PinMap pins, IReadOnlyDictionary<string, bool> holds) =>
        BsdlNand8Bus.Create(link.Session, link.Chain, link.TapIndex, pins, link.Policy, holds);

    private Result<BsdlI2cBus, JtagError> OpenI2c(DeviceLink link, I2cPinMap pins, IReadOnlyDictionary<string, bool> holds) =>
        BsdlI2cBus.Create(link.Session, link.Chain, link.TapIndex, pins, link.Policy, holds);

    private Result<BsdlParallelBus, JtagError> OpenParallel(DeviceLink link, ParallelPinMap pins, IReadOnlyDictionary<string, bool> holds) =>
        BsdlParallelBus.Create(link.Session, link.Chain, link.TapIndex, pins, link.Policy, holds);

    private Result<ChipMemory, JtagError> OpenMemory(DeviceLink link, CopperDeviceMap map, ChipWiring chip)
    {
        if (chip.Parallel is { } parallel)
            return OpenParallel(link, parallel, chip.Holds).Map(bus => (ChipMemory)new ParallelMemory(bus, chip.Spec));
        if (chip.Address is byte address)
            return OpenI2c(link, map.I2c!.Pins, chip.Holds).Map(bus => (ChipMemory)new I2cMemory(bus, address, chip.Spec));
        return OpenSpi(link, chip.Pins!, chip.Holds).Map(bus => (ChipMemory)new SpiMemory(bus, chip.Spec));
    }

    private async ValueTask<Result<ChipIntegrityResult, JtagError>> CheckChipAsync(
        DeviceLink link, CopperDeviceMap map, ChipWiring chip, CancellationToken ct)
    {
        if (chip.Pins is { } pins)
        {
            return OpenSpi(link, pins, chip.Holds).TryGetValue(out BsdlSpiBus? spi, out JtagError? spiErr)
                ? await ChipIntegrityVerifier.VerifySpiAsync(spi, chip.Spec, ct).ConfigureAwait(false)
                : spiErr;
        }

        if (chip.Address is byte address)
        {
            return OpenI2c(link, map.I2c!.Pins, chip.Holds).TryGetValue(out BsdlI2cBus? i2c, out JtagError? i2cErr)
                ? await ChipIntegrityVerifier.VerifyI2cAsync(i2c, address, chip.Spec, ct).ConfigureAwait(false)
                : i2cErr;
        }

        if (chip.Parallel is { } parallel)
        {
            return OpenParallel(link, parallel, chip.Holds).TryGetValue(out BsdlParallelBus? bus, out JtagError? busErr)
                ? await ChipIntegrityVerifier.VerifyParallelAsync(bus, chip.Spec, ct).ConfigureAwait(false)
                : busErr;
        }

        return new ChipIntegrityResult(chip.Spec.Name, chip.Spec.Kind.ToString(), ChipCheckOutcome.NotTested,
            "Kept deselected and never accessed, so its wiring is not proven.", []);
    }

    /// <summary>Turns a dedicated verifier's outcome into a list entry; a mismatch is a finding, anything else stops the run.</summary>
    private static Result<ChipIntegrityResult, JtagError> ToResult<T>(
        string name, Result<T, JtagError> verified, Func<T, IReadOnlyList<RegisterReading>> readings)
    {
        if (verified.TryGetValue(out T? report, out JtagError? error))
            return new ChipIntegrityResult(name, name, ChipCheckOutcome.Pass, "The chip answered correctly.", readings(report));
        return error is JtagError.DeviceMismatch
            ? new ChipIntegrityResult(name, name, ChipCheckOutcome.Fail, error.Message, [])
            : error;
    }

    private ValueTask<Result<T, JtagError>> MemoryAsync<T>(
        string name, string? faultSpecs, Func<ChipMemory, ValueTask<Result<T, JtagError>>> operate, CancellationToken ct) =>
        WithDeviceAsync("chips", m => m, faultSpecs, async (link, map) =>
        {
            ChipWiring? chip = map.Chips.FirstOrDefault(c => string.Equals(c.Spec.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (chip is null || chip.Spec.Kind == ChipKind.KeepDeselected)
            {
                string known = string.Join(", ", map.Chips.Where(c => ChipMemory.IsSupported(c.Spec.Kind)).Select(c => c.Spec.Name));
                return new JtagError.Validation("chip", $"No memory is named '{name}'. Described memories: {(known.Length > 0 ? known : "none")}.");
            }

            return OpenMemory(link, map, chip).TryGetValue(out ChipMemory? memory, out JtagError? busErr)
                ? await operate(memory).ConfigureAwait(false)
                : busErr;
        }, ct);

    private ValueTask<Result<T, JtagError>> OnfiAsync<T>(
        string? faultSpecs, Func<INand8Bus, ValueTask<Result<T, JtagError>>> operate, CancellationToken ct) =>
        WithDeviceAsync("onfiNand", m => m.OnfiNand, faultSpecs, async (link, chip) =>
            OpenNand(link, chip.Pins, chip.Holds).TryGetValue(out BsdlNand8Bus? bus, out JtagError? busErr)
                ? await operate(bus).ConfigureAwait(false)
                : busErr, ct);

    /// <summary>
    /// Runs <paramref name="operate"/> against one external chip: on the virtual bench when the host has one, otherwise on the
    /// pinned probe using the board file's wiring. On a real probe the chain must identify as declared before any pin is
    /// driven, and the chain is reset afterwards so no pin stays driven.
    /// <satisfies id="JF-DEV-004"/>
    /// <satisfies id="JF-SAFE-001"/>
    /// </summary>
    private async ValueTask<Result<T, JtagError>> WithDeviceAsync<TWiring, T>(
        string name,
        Func<CopperDeviceMap, TWiring?> select,
        string? faultSpecs,
        Func<DeviceLink, TWiring, ValueTask<Result<T, JtagError>>> operate,
        CancellationToken ct)
        where TWiring : class
    {
        if (host.CopperBenchFactory is not null)
        {
            if (!CreateCopperBoard(faultSpecs).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
                return boardErr;
            await using var simulated = board.Transport;
            return await operate(new DeviceLink(new JtagChainSession(simulated), board.Chain, board.TapIndex, host.SafetyPolicy),
                select(CopperDeviceMap.FromVirtualBoard(board))!).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(faultSpecs))
            return new JtagError.Validation("fault", "Fault injection is only permitted on the simulated copper bench.");
        if (host.Devices is null || select(host.Devices) is not { } wiring)
        {
            return new JtagError.Validation("board",
                $"No '{name}' chip is described for probe '{host.ProbeEndpoint}'. Add devices.{name} to the board file passed with --board-file, or use '--board copper-bench' for the simulated bench.");
        }

        if (host.Chain.Count == 0)
            return new JtagError.Validation("bsdl", "Driving pins needs the target's BSDL file. Pass it with --bsdl.");

        if (!(await OpenTransportAsync(ct).ConfigureAwait(false)).TryGetValue(out IBatchedJtagTransport? transport, out JtagError? openErr))
            return openErr;
        await using (transport)
        {
            var session = new JtagChainSession(transport);
            if ((await ConfirmChainAsync(session, ct).ConfigureAwait(false)).TryGetError(out JtagError? chainErr))
                return chainErr;

            Result<T, JtagError> result;
            bool released = false;
            try
            {
                result = await operate(new DeviceLink(session, host.Chain, 0, host.SafetyPolicy), wiring).ConfigureAwait(false);
            }
            finally
            {
                released = (await session.ReleaseToSafeBypassAsync(CancellationToken.None).ConfigureAwait(false)).IsOk;
            }

            if (released || !result.IsOk)
                return result;
            return new JtagError.OutcomeUnknown(
                new RecoveryReport(name, host.ProbeEndpoint, SafeStateAttempted: true, SafeStateConfirmed: false,
                    Guidance: "The chip operation itself succeeded, but the chain reset failed, so pins may still be driven. Power-cycle or reset the board."),
                "The operation succeeded but the pins could not be confirmed released.");
        }
    }

    /// <summary>Checks that the discovered chain is the declared one. Driving pins with the wrong BSDL can damage a board.</summary>
    private async ValueTask<Result<Unit, JtagError>> ConfirmChainAsync(JtagChainSession session, CancellationToken ct)
    {
        if (!(await session.DiscoverAsync(host.Catalog, ct).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<DiscoveredDevice>? found, out JtagError? error))
            return error;
        if (found.Count != host.Chain.Count)
        {
            return new JtagError.DeviceMismatch($"{host.Chain.Count} device(s)", $"{found.Count} device(s)",
                $"The scan chain has {found.Count} device(s) but {host.Chain.Count} declared, so no pin was driven.");
        }

        for (int i = 0; i < found.Count; i++)
        {
            ChainTap declared = host.Chain[i];
            BsdlIdCode? pattern = declared.Model?.IdCode;
            if (pattern is null && declared.IdCode == 0)
            {
                return new JtagError.Validation("expectedIdCodeHex",
                    $"'{declared.Name}' cannot be confirmed: its BSDL has no IDCODE. Set expectedIdCodeHex in the board file.");
            }

            // The top four bits are the silicon revision, which a board file should not have to track.
            const uint IgnoreRevision = 0x0FFF_FFFF;
            bool matches = found[i].IdCode is uint id
                && (pattern is null || pattern.Matches(id))
                && (declared.IdCode == 0 || (id & IgnoreRevision) == (declared.IdCode & IgnoreRevision));
            if (!matches)
            {
                string actual = found[i].IdCode is uint read ? $"0x{read:X8}" : "no IDCODE";
                return new JtagError.DeviceMismatch(
                    pattern is not null ? $"{declared.Model!.Entity} ({pattern.Pattern})" : $"0x{declared.IdCode:X8}", actual,
                    $"Device {i} ('{declared.Name}') reports {actual}, which does not match the BSDL or board file, so no pin was driven.");
            }
        }

        return Unit.Value;
    }

    private const int MaxInlineReadBytes = 64 * 1024;
    private static readonly string[] ImageExtensions = [".bin", ".img", ".raw"];

    private async ValueTask<Result<string, JtagError>> ReadOnfiNandToJsonAsync(
        long page, int column, int length, bool includeSpare, string? outPath, string? fault, CancellationToken ct)
    {
        string? resolved = null;
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            if (!ResolveWorkspaceFile(outPath, "outPath", ImageExtensions).TryGetValue(out resolved, out JtagError? pathErr))
                return pathErr;
            if (File.Exists(resolved))
                return new JtagError.Validation("outPath", $"'{outPath}' already exists; choose a new file name.");
        }
        else if (length > MaxInlineReadBytes)
        {
            return new JtagError.Validation("length", $"Reads over {MaxInlineReadBytes} bytes need an output file (outPath).");
        }

        if (!(await ReadOnfiNandAsync(page, column, length, includeSpare, fault, ct).ConfigureAwait(false)).TryGetValue(out OnfiNandReadReport? r, out JtagError? readErr))
            return readErr;
        if (resolved is not null)
        {
            try
            {
                await using var file = new FileStream(resolved, FileMode.CreateNew, FileAccess.Write);
                await file.WriteAsync(r.Data, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new JtagError.Validation("outPath", $"Could not write '{outPath}': {ex.Message}");
            }
        }

        return JsonSerializer.Serialize(new
        {
            r.Geometry,
            r.Page,
            r.Column,
            r.IncludesSpare,
            Length = r.Data.Length,
            HexData = resolved is null ? Convert.ToHexString(r.Data) : null,
            OutputPath = resolved,
        }, JsonOptions);
    }

    private Result<byte[], JtagError> ReadPayload(IReadOnlyDictionary<string, string> args)
    {
        bool hasHex = args.TryGetValue("hexData", out string? hex) && !string.IsNullOrWhiteSpace(hex);
        bool hasPath = args.TryGetValue("path", out string? path) && !string.IsNullOrWhiteSpace(path);
        if (hasHex == hasPath)
            return new JtagError.Validation("hexData", "Provide the data as either hexData or path, not both.");
        if (hasHex)
            return TryParseHexBytes(hex!);
        if (!ResolveWorkspaceFile(path!, "path", ImageExtensions).TryGetValue(out string? full, out JtagError? pathErr))
            return pathErr;
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists)
                return new JtagError.Validation("path", $"Image '{path}' was not found.");
            if (info.Length is 0 or > OnfiNand8Programmer.MaxImageBytes)
                return new JtagError.Validation("path", $"Image must be 1 to {OnfiNand8Programmer.MaxImageBytes} bytes.");
            return File.ReadAllBytes(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new JtagError.Validation("path", $"Could not read '{path}': {ex.Message}");
        }
    }

    private static bool Flag(IReadOnlyDictionary<string, string> args, string name) =>
        args.TryGetValue(name, out string? text) && text.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static bool TryNumber(
        IReadOnlyDictionary<string, string> args, string name, uint? fallback, out uint value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out JtagError? error)
    {
        value = fallback ?? 0;
        error = null;
        if (!args.TryGetValue(name, out string? text) || string.IsNullOrWhiteSpace(text))
        {
            if (fallback is null)
                error = new JtagError.Validation(name, $"Argument '{name}' is required.");
        }
        else if (!TryParseUInt(text, out value) || value > int.MaxValue)
        {
            error = new JtagError.Validation(name, $"Argument '{name}' must be a decimal or 0x hex number, got '{text}'.");
        }

        return error is null;
    }

    private Result<VirtualPcbBoard, JtagError> CreateCopperBoard(string? faultSpecs)
    {
        if (!string.IsNullOrWhiteSpace(faultSpecs) && !host.IsSimulated)
            return new JtagError.Validation("fault", "Fault injection is only permitted on simulated probes.");

        if (host.CopperBenchFactory is null)
            return new JtagError.Validation("board", $"Copper bench is not configured on probe '{host.ProbeEndpoint}'. Start with '--board copper-bench' or JtagHostContext.CopperBenchSimulated.");

        return BoardFault.ParseList(faultSpecs).Bind(faults => host.CopperBenchFactory(faults));
    }

    private Result<VirtualInterconnectBoard, JtagError> CreateInterconnectBoard(string? faultSpecs)
    {
        if (!string.IsNullOrWhiteSpace(faultSpecs) && !host.IsSimulated)
            return new JtagError.Validation("fault", "Fault injection is only permitted on simulated probes.");

        if (host.InterconnectBenchFactory is null)
            return new JtagError.Validation("board", $"Interconnect bench is not configured on probe '{host.ProbeEndpoint}'. Start with '--board interconnect-bench' or JtagHostContext.InterconnectBenchSimulated.");

        return BoardFault.ParseList(faultSpecs).Bind(faults => host.InterconnectBenchFactory(faults));
    }

    private IReadOnlyDictionary<int, PinSafetyPolicy> BuildPolicies(IReadOnlyList<ChainTap> chain, PinSafetyPolicy extra)
    {
        var merged = new PinSafetyPolicy(host.SafetyPolicy.Forbidden.Concat(extra.Forbidden));
        var dict = new Dictionary<int, PinSafetyPolicy>(chain.Count);
        for (int i = 0; i < chain.Count; i++)
            dict[i] = merged;
        return dict;
    }

    private static bool TryParseAlgorithm(string text, out InterconnectAlgorithm algorithm)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "modified_counting" or "modifiedcounting":
                algorithm = InterconnectAlgorithm.ModifiedCounting;
                return true;
            case "true_complement" or "truecomplement":
                algorithm = InterconnectAlgorithm.TrueComplement;
                return true;
            case "walking1" or "walking_one" or "walkingone":
                algorithm = InterconnectAlgorithm.WalkingOne;
                return true;
            case "walking0" or "walking_zero" or "walkingzero":
                algorithm = InterconnectAlgorithm.WalkingZero;
                return true;
            default:
                algorithm = InterconnectAlgorithm.TrueComplement;
                return false;
        }
    }

    private static bool TryParseUInt(string text, out uint value)
    {
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out value);
        return uint.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static Result<byte[], JtagError> TryParseHexBytes(string hex)
    {
        string clean = new(hex.Where(c => !char.IsWhiteSpace(c) && c != '_' && c != '-').ToArray());
        if (clean.Length == 0 || (clean.Length & 1) != 0)
            return new JtagError.Validation("hexData", "Hex payload must be a non-empty even-length hexadecimal string.");
        try
        {
            return Convert.FromHexString(clean);
        }
        catch (FormatException ex)
        {
            return new JtagError.Validation("hexData", $"Invalid hex payload: {ex.Message}");
        }
    }

    private static BsdlSummary Summarize(BsdlModel m) => new(
        m.Entity,
        m.IdCode?.Pattern,
        m.InstructionLength,
        m.BoundaryLength,
        new BsdlCellGraph(m).Pins.Count,
        m.Instructions.Select(i => i.Name).Distinct().ToList(),
        m.Supports1149_6,
        m.DesignWarnings ?? []);

    private JtagCommandDescriptor Authorized(string id, out JtagError? denied)
    {
        JtagCommandDescriptor descriptor = Descriptors.First(d => d.Id == id);
        denied = (host.GrantedCapabilities & descriptor.RequiredCapabilities) != descriptor.RequiredCapabilities
            ? new JtagError.Unauthorized(
                descriptor.RequiredCapabilities.ToString(),
                $"Command '{id}' requires capability {descriptor.RequiredCapabilities}, which was not granted at startup.")
            : null;
        return descriptor;
    }

    private Result<T, JtagError> Run<T>(string id, Func<Result<T, JtagError>> execute)
    {
        using var stage = Log.Stage("command." + id);

        // Stage 1: authorize against startup-granted capabilities (no escalation at run time).
        Authorized(id, out JtagError? denied);
        if (denied is not null)
            return denied;

        // Stage 2: execute (safety fence checks are part of the command body).
        return execute();
    }

    private async ValueTask<Result<T, JtagError>> RunAsync<T>(string id, Func<ValueTask<Result<T, JtagError>>> execute)
    {
        using var stage = Log.Stage("command." + id);

        Authorized(id, out JtagError? denied);
        if (denied is not null)
            return denied;

        try
        {
            return await execute().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new JtagError.Cancelled($"Command '{id}' was cancelled.");
        }
    }

    private Result<T, JtagError> RunValue<T>(string id, Func<T> execute) =>
        Run(id, () => new Result<T, JtagError>(execute()));

    private static Result<string, JtagError> ToJson<T>(Result<T, JtagError> result) =>
        result.TryGetValue(out T? value, out JtagError? error)
            ? JsonSerializer.Serialize(value, JsonOptions)
            : error;

    private static bool TryArg(IReadOnlyDictionary<string, string> args, string name, out string value, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out JtagError? error)
    {
        if (args.TryGetValue(name, out string? v) && !string.IsNullOrWhiteSpace(v))
        {
            value = v;
            error = null;
            return true;
        }

        value = "";
        error = new JtagError.Validation(name, $"Argument '{name}' is required.");
        return false;
    }
}
