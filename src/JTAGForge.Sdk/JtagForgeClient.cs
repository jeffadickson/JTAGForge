using JTAGForge.Bsdl;
using JTAGForge.CameoJtag;
using JTAGForge.Commands;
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
}
