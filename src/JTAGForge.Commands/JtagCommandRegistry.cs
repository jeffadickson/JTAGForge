using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions.Transports;
using JTAGForge.Bsdl;
using JTAGForge.CameoJtag;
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
            new("cameo.preflight", "Type-check and hermetically run a Cameo-JTAG script.", JtagCapabilities.ReadOnly),
            new("pin.drive_dryrun", "Authorize and safety-check a pin drive without emitting any TCK edge.", JtagCapabilities.ExtestDrive),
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
        {
            string root = Path.GetFullPath(host.WorkspaceRoot);
            string full;
            try
            {
                full = Path.GetFullPath(path, root);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new Result<BsdlSummary, JtagError>(new JtagError.Validation("path", $"Invalid path: {ex.Message}"));
            }

            string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                return new Result<BsdlSummary, JtagError>(new JtagError.Validation("path", "Path is outside the workspace root."));
            string ext = Path.GetExtension(full);
            if (!ext.Equals(".bsd", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".bsdl", StringComparison.OrdinalIgnoreCase))
                return new Result<BsdlSummary, JtagError>(new JtagError.Validation("path", "Only .bsd and .bsdl files may be read."));
            return BsdlParser.ParseFile(full).Map(m => Summarize(m));
        });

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

    /// <summary>Authorizes and safety-checks driving <paramref name="pin"/>; emits no TCK edge.</summary>
    public Result<Unit, JtagError> PinDriveDryRun(string pin) =>
        Run("pin.drive_dryrun", () => host.SafetyPolicy.CheckCanDrive(pin));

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
                if (!TryArg(args, "source", out string source, out JtagError? e3)) return e3;
                args.TryGetValue("fileName", out string? fileName);
                return ToJson(Preflight(source, fileName ?? "script.cameo"));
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
            default:
                return new JtagError.Validation("command", $"Unknown command '{commandId}'.");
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
