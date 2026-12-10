using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions.Transports;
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

    /// <summary>Resets the pinned probe and discovers the scan chain.</summary>
    public async ValueTask<Result<IReadOnlyList<DiscoveredDevice>, JtagError>> ScanChainAsync(CancellationToken cancellationToken = default) =>
        await RunAsync("chain.scan", async () =>
        {
            await using IBatchedJtagTransport transport = host.TransportFactory();
            return await new JtagChainSession(transport).DiscoverAsync(host.Catalog, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>Samples one device's boundary register (read-only; no pin is driven).</summary>
    public async ValueTask<Result<PinSampleResult, JtagError>> SamplePinsAsync(int tapIndex = 0, CancellationToken cancellationToken = default) =>
        await RunAsync("pin.sample", async () =>
        {
            await using IBatchedJtagTransport transport = host.TransportFactory();
            Result<BsrSnapshot, JtagError> sampled = await new JtagChainSession(transport)
                .SampleAsync(host.Chain, tapIndex, cancellationToken).ConfigureAwait(false);
            return sampled.Map(s => new PinSampleResult(tapIndex, s.Graph.Model.Entity, s.ReadAllPins()));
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
                source, fileName, host.SafetyPolicy, faults, resolvedFst, cancellationToken: cancellationToken);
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

            if (host.CopperBenchFactory is not null)
            {
                if (!CreateCopperBoard(faultSpecs).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
                    return new Result<CameoExecutionReport, JtagError>(boardErr);
                transport = board.Transport;
                chain = board.Chain;
                catalog = [board.Model];
                policy = CameoAnnotationExtractor.MergeSafetyPolicy(policy, board.SafetyPolicy.Forbidden);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(faultSpecs))
                    return new Result<CameoExecutionReport, JtagError>(
                        new JtagError.Validation("fault", $"Fault injection requires a copper-bench host; pinned probe is '{host.ProbeEndpoint}'."));
                transport = host.TransportFactory();
                chain = host.Chain;
                catalog = host.Catalog;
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
                    CancellationToken: cancellationToken);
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

            if (!CreateCopperBoard(faultSpecs).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
                return new Result<SpiNorCopperCommandResult, JtagError>(boardErr);

            BsrWaveformRecorder? recorder = resolvedFst is not null ? new BsrWaveformRecorder() : null;
            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            if (!BsdlSpiBus.Create(session, board.Chain, board.TapIndex, board.NorPins, host.SafetyPolicy, recorder)
                .TryGetValue(out BsdlSpiBus? bus, out JtagError? busErr))
                return new Result<SpiNorCopperCommandResult, JtagError>(busErr);

            Result<SpiNorCopperReport, JtagError> verified =
                await JedecSpiNorVerifier.VerifyAsync(bus, board.NorExpectation, cancellationToken).ConfigureAwait(false);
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
        await RunAsync("copper.verify_spi_nand", async () =>
        {
            if (!CreateCopperBoard(faultSpecs).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
                return new Result<SpiNandCopperReport, JtagError>(boardErr);

            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            if (!BsdlSpiBus.Create(session, board.Chain, board.TapIndex, board.NandPins, host.SafetyPolicy)
                .TryGetValue(out BsdlSpiBus? bus, out JtagError? busErr))
                return new Result<SpiNandCopperReport, JtagError>(busErr);

            return await SpiNandVerifier.VerifyAsync(bus, board.NandExpectation, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// Verifies 8-bit parallel ONFI NAND copper connectivity (reset, R/B#, ONFI signature, ID, status, CRC-16) without writing.
    /// <satisfies id="JF-DEV-003"/>
    /// </summary>
    public async ValueTask<Result<OnfiNandCopperReport, JtagError>> VerifyOnfiNandAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("copper.verify_onfi_nand", async () =>
        {
            if (!CreateCopperBoard(faultSpecs).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
                return new Result<OnfiNandCopperReport, JtagError>(boardErr);

            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            if (!BsdlNand8Bus.Create(session, board.Chain, board.TapIndex, board.OnfiPins, host.SafetyPolicy)
                .TryGetValue(out BsdlNand8Bus? bus, out JtagError? busErr))
                return new Result<OnfiNandCopperReport, JtagError>(busErr);

            return await OnfiNand8Verifier.VerifyAsync(bus, board.OnfiExpectation, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// Scans the I2C bus for acknowledging devices and verifies idle SCL/SDA pull-ups.
    /// <satisfies id="JF-DEV-001"/>
    /// </summary>
    public async ValueTask<Result<I2cScanReport, JtagError>> ScanI2cAsync(
        string? faultSpecs = null, CancellationToken cancellationToken = default) =>
        await RunAsync("copper.scan_i2c", async () =>
        {
            if (!CreateCopperBoard(faultSpecs).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
                return new Result<I2cScanReport, JtagError>(boardErr);

            await using var transport = board.Transport;
            var session = new JtagChainSession(transport);
            if (!BsdlI2cBus.Create(session, board.Chain, board.TapIndex, board.I2cPins, host.SafetyPolicy)
                .TryGetValue(out BsdlI2cBus? bus, out JtagError? busErr))
                return new Result<I2cScanReport, JtagError>(busErr);

            return await I2cBusScanner.ScanAsync(bus, I2cBusScanner.DefaultAddresses, board.ExpectedI2cAddresses, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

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

    private Result<VirtualPcbBoard, JtagError> CreateCopperBoard(string? faultSpecs)
    {
        if (!string.IsNullOrWhiteSpace(faultSpecs) && !host.IsSimulated)
            return new JtagError.Validation("fault", "Fault injection is only permitted on simulated probes.");

        if (host.CopperBenchFactory is null)
            return new JtagError.Validation("board", $"Copper bench is not configured on probe '{host.ProbeEndpoint}'. Start with '--board copper-bench' or JtagHostContext.CopperBenchSimulated.");

        return BoardFault.ParseList(faultSpecs).Bind(faults => host.CopperBenchFactory(faults));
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
