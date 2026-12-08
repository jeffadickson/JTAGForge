using JTAGForge.CameoJtag;
using JTAGForge.Commands;
using JTAGForge.Sdk;
using Xunit;

namespace JTAGForge.UnitTests;

/// <summary>Cameo-JTAG hermetic preflight tests.</summary>
public class CameoJtagTests
{
    private static readonly PinSafetyPolicy Policy = new(["GND"]);

    /// <verifies id="JF-LANG-001"/>
    /// <verifies id="JF-LANG-002"/>
    [Fact]
    public void Hermetic_script_calls_jtag_host_module_deterministically()
    {
        const string source = "return jtag.is_pin_allowed(\"L14\"), jtag.is_pin_allowed(\"GND\"), jtag.version()";

        var first = CameoJtagEngine.Preflight(source, "t.cameo", Policy);
        var second = CameoJtagEngine.Preflight(source, "t.cameo", Policy);

        Assert.True(first.TryGetValue(out CameoPreflightResult? a, out JtagError? err1), err1?.Message);
        Assert.True(second.TryGetValue(out CameoPreflightResult? b, out _));
        Assert.Equal(["true", "false", "0.1.0"], a.Values);
        Assert.Equal(a.Values, b.Values);
    }

    /// <verifies id="JF-LANG-002"/>
    [Fact]
    public void Syntax_error_is_validation_error()
    {
        var result = CameoJtagEngine.Preflight("let = = 3", "bad.cameo", Policy);
        Assert.True(result.TryGetError(out JtagError? error));
        Assert.IsType<JtagError.Validation>(error);
    }

    /// <verifies id="JF-LANG-002"/>
    [Fact]
    public void Hermetic_profile_denies_filesystem_access()
    {
        var result = CameoJtagEngine.Preflight("return fs.read(\"C:/Windows/win.ini\")", "fs.cameo", Policy);
        Assert.True(result.IsError);
    }
}

/// <summary>Command registry, MCP policy and SDK parity tests.</summary>
public class CommandAndMcpPolicyTests
{
    /// <verifies id="JF-MCP-001"/>
    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public void Default_read_only_host_rejects_extest_drive()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        Assert.True(registry.PinDriveDryRun("L14").TryGetError(out JtagError? error));
        Assert.IsType<JtagError.Unauthorized>(error);
    }

    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public void Explicit_opt_in_allows_drive_but_fence_still_blocks_forbidden_pins()
    {
        var host = JtagHostContext.ReadOnlySimulated.WithGranted(JtagCapabilities.ExtestDrive);
        var registry = new JtagCommandRegistry(host);

        Assert.True(registry.PinDriveDryRun("L14").IsOk);
        Assert.True(registry.PinDriveDryRun("PWR_EN").TryGetError(out JtagError? error));
        Assert.IsType<JtagError.SafetyViolation>(error);
    }

    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public void Invoke_validates_arguments_and_unknown_commands()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        Assert.True(registry.Invoke("pin.check_safety", new Dictionary<string, string>()).TryGetError(out JtagError? missing));
        Assert.IsType<JtagError.Validation>(missing);
        Assert.True(registry.Invoke("nope", new Dictionary<string, string>()).TryGetError(out JtagError? unknown));
        Assert.IsType<JtagError.Validation>(unknown);
        Assert.True(registry.Invoke("system.info", new Dictionary<string, string>()).TryGetValue(out string? json, out _));
        Assert.Contains("\"JTAGForge\"", json);
    }

    /// <verifies id="JF-SDK-001"/>
    /// <verifies id="JF-OBS-001"/>
    [Fact]
    public void Sdk_client_mirrors_registry_behavior()
    {
        var client = new JtagForgeClient(JtagHostContext.ReadOnlySimulated);
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        Assert.Equal(registry.Descriptors.Select(d => d.Id), client.Commands.Select(d => d.Id));
        Assert.True(client.Info().TryGetValue(out SystemInfo? info, out _));
        Assert.Equal("simulated://tang-primer-20k", info.ProbeEndpoint);
        Assert.True(client.DriveDryRun("L14").TryGetError(out JtagError? error));
        Assert.IsType<JtagError.Unauthorized>(error);
        Assert.True(client.ValidateBsdl(TestModels.ValidModel()).IsOk);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Bsdl_validate_command_folds_errors_into_one_validation_error()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);
        var bad = TestModels.ValidModel() with { Instructions = [] };

        Assert.True(registry.ValidateBsdl(bad).TryGetError(out JtagError? error));
        var v = Assert.IsType<JtagError.Validation>(error);
        Assert.Contains("EXTEST", v.Message);
    }
}
