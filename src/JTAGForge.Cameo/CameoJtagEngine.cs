using Cameo;
using Cameo.Runtime;
using Cameo.Runtime.Interop;
using RailwayForge;

namespace JTAGForge.CameoJtag;

/// <summary>Outcome of a successful hermetic Cameo-JTAG preflight run.</summary>
/// <param name="Values">String form of the values the script returned.</param>
/// <param name="Warnings">Type-checker warnings.</param>
public sealed record class CameoPreflightResult(IReadOnlyList<string> Values, IReadOnlyList<string> Warnings);

/// <summary>The <c>jtag</c> host module visible to Cameo-JTAG scripts.</summary>
/// <param name="policy">Pin safety policy backing <c>is_pin_allowed</c>.</param>
public sealed class JtagHostModule(PinSafetyPolicy policy)
{
    /// <summary>JTAGForge version string.</summary>
    [Expose("version")]
    public string Version() => "0.1.0";

    /// <summary>Whether the safety policy allows driving <paramref name="pin"/>.</summary>
    [Expose("is_pin_allowed")]
    public bool IsPinAllowed(string pin) => policy.CheckCanDrive(pin).IsOk;
}

/// <summary>
/// Hermetic Cameo-JTAG engine: no filesystem, network or hardware access.
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-LANG-002"/>
/// </summary>
public static class CameoJtagEngine
{
    /// <summary>Type-checks and runs <paramref name="source"/> hermetically.</summary>
    public static Result<CameoPreflightResult, JtagError> Preflight(
        string source,
        string fileName,
        PinSafetyPolicy policy,
        long maxSteps = 1_000_000)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(policy);

        try
        {
            using CameoEngine engine = CameoEngine.CreateHermetic(maxSteps);
            engine.Expose("jtag", new JtagHostModule(policy));

            var diagnostics = engine.Check(source, fileName);
            var errors = diagnostics.Where(d => !d.IsWarning).ToList();
            var warnings = diagnostics.Where(d => d.IsWarning).Select(Format).ToList();
            if (errors.Count > 0)
                return new JtagError.Validation(fileName, string.Join("; ", errors.Select(Format)));

            RunResult run = engine.TryRunString(source, fileName);
            return run switch
            {
                RunCompleted c => new CameoPreflightResult(c.Values.Select(v => v.ToString() ?? "").ToList(), warnings),
                CompileFailed f => new JtagError.Validation(fileName, string.Join("; ", f.Diagnostics.Select(Format))),
                RuntimeFailed r => new JtagError.Validation(fileName, r.Message),
                RunAborted a => new JtagError.Cancelled($"Script aborted: {a.Reason}."),
                RunExited e => new JtagError.Validation(fileName, $"Script called exit({e.Code})."),
            };
        }
        catch (Exception ex)
        {
            return new JtagError.Unexpected(ex.Message, ex.GetType().Name);
        }
    }

    private static string Format(global::Cameo.Runtime.Syntax.Diagnostic d) =>
        $"{d.File}({d.Line},{d.Col}): {d.Message}";
}
