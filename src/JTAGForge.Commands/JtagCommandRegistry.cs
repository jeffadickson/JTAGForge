using System.Text.Json;
using System.Text.Json.Serialization;
using JTAGForge.Bsdl;
using JTAGForge.CameoJtag;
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
    /// Adapters (CLI, MCP) use this single entry point.
    /// </summary>
    public Result<string, JtagError> Invoke(string commandId, IReadOnlyDictionary<string, string> args)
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

    private Result<T, JtagError> Run<T>(string id, Func<Result<T, JtagError>> execute)
    {
        JtagCommandDescriptor descriptor = Descriptors.First(d => d.Id == id);
        using var stage = Log.Stage("command." + id);

        // Stage 1: authorize against startup-granted capabilities (no escalation at run time).
        if ((host.GrantedCapabilities & descriptor.RequiredCapabilities) != descriptor.RequiredCapabilities)
        {
            return new JtagError.Unauthorized(
                descriptor.RequiredCapabilities.ToString(),
                $"Command '{id}' requires capability {descriptor.RequiredCapabilities}, which was not granted at startup.");
        }

        // Stage 2: execute (safety fence checks are part of the command body).
        return execute();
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
