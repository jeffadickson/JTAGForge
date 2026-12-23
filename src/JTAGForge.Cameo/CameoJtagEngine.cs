using System.Reflection;
using Cameo;
using Cameo.Runtime;
using Cameo.Runtime.Syntax;
using JTAGForge.Buses;
using JTAGForge.Simulation;
using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.CameoJtag;

/// <summary>Outcome of a successful hermetic Cameo-JTAG preflight run.</summary>
/// <param name="Values">String form of the values the script returned.</param>
/// <param name="Warnings">Type-checker warnings.</param>
public sealed record class CameoPreflightResult(IReadOnlyList<string> Values, IReadOnlyList<string> Warnings);

/// <summary>
/// Hermetic Cameo-JTAG execution engine: static type-checking, <c>SharpUnits</c> dimension safety,
/// declarative <c>@board</c>/<c>@safety</c>/<c>@test</c>/<c>@req</c> annotations, virtual-PCB preflight,
/// and pinned-probe execution with zero host filesystem or network access.
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-LANG-002"/>
/// </summary>
public static class CameoJtagEngine
{
    /// <summary>Type-checks and runs <paramref name="source"/> hermetically with no transport attached.</summary>
    public static Result<CameoPreflightResult, JtagError> Preflight(
        string source,
        string fileName,
        PinSafetyPolicy policy,
        long maxSteps = 1_000_000)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(policy);

        var ctx = new CameoExecutionContext(policy, JtagCapabilities.ReadOnly, MaxSteps: maxSteps);
        return Execute(source, fileName, ctx).Map(r => new CameoPreflightResult(r.Values, r.Warnings));
    }

    /// <summary>
    /// Hermetically type-checks and dry-runs <paramref name="source"/> against an ephemeral in-memory
    /// <see cref="VirtualPcbBoard"/> with optional injected <paramref name="faults"/> and optional <c>.fst</c> export.
    /// Zero host filesystem, network, or physical hardware side effects occur.
    /// </summary>
    public static Result<CameoExecutionReport, JtagError> PreflightSimulated(
        string source,
        string fileName,
        PinSafetyPolicy? extraPolicy = null,
        IEnumerable<BoardFault>? faults = null,
        string? fstOutputPath = null,
        long maxSteps = 2_000_000,
        CancellationToken cancellationToken = default,
        bool allowFlashWrite = false,
        IReadOnlyList<string>? modulePaths = null,
        Func<VirtualPcbBoard, CameoBoard>? describeBoard = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (!VirtualPcbBoard.CreateCopperBench(faults).TryGetValue(out VirtualPcbBoard? board, out JtagError? boardErr))
            return boardErr;

        PinSafetyPolicy merged = extraPolicy is null
            ? board.SafetyPolicy
            : CameoAnnotationExtractor.MergeSafetyPolicy(board.SafetyPolicy, extraPolicy.Forbidden);

        JtagCapabilities caps = JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive;
        if (allowFlashWrite)
            caps |= JtagCapabilities.FlashWrite;

        var ctx = new CameoExecutionContext(
            SafetyPolicy: merged,
            GrantedCapabilities: caps,
            Transport: board.Transport,
            Chain: board.Chain,
            Catalog: [board.Model],
            BoardName: "simulated://copper-bench",
            IsSimulated: true,
            FstOutputPath: fstOutputPath,
            FstScope: "cameo_jtag",
            MaxSteps: maxSteps,
            CancellationToken: cancellationToken,
            ModulePaths: modulePaths,
            Board: describeBoard?.Invoke(board));

        return Execute(source, fileName, ctx);
    }

    /// <summary>
    /// Type-checks, extracts annotations, applies declarative <c>@safety</c> restrictions, and runs
    /// <paramref name="source"/> inside a hermetic Cameo VM bound to <paramref name="context"/>.
    /// </summary>
    public static Result<CameoExecutionReport, JtagError> Execute(
        string source,
        string fileName,
        CameoExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);

        using var stage = Log.Stage("cameo.execute");
        WireTraceRecorder? trace = context.Transport is not null ? new WireTraceRecorder(context.Transport) : null;
        JtagChainSession? session = trace is not null ? new JtagChainSession(trace) : null;
        Result<CameoExecutionReport, JtagError> result = Run(source, fileName, context, trace, session);

        // A script that used the board file's chips on real hardware must not leave pins driven, however it ended.
        if (context.Board?.ConfirmTarget is null || session is null || trace!.BatchCount == 0
            || session.ReleaseToSafeBypassAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult().IsOk || !result.IsOk)
            return result;
        return new JtagError.OutcomeUnknown(
            new RecoveryReport("cameo.run", context.BoardName, SafeStateAttempted: true, SafeStateConfirmed: false,
                Guidance: "The script finished, but the chain reset failed, so pins may still be driven. Power-cycle or reset the board."),
            "The script finished but the pins could not be confirmed released.");
    }

    private static Result<CameoExecutionReport, JtagError> Run(
        string source, string fileName, CameoExecutionContext context, WireTraceRecorder? trace, JtagChainSession? session)
    {
        try
        {
            IReadOnlyList<string> resolvedModulePaths = ResolveModulePaths(context.ModulePaths);
            using CameoEngine engine = CameoEngine.CreateHermetic(context.MaxSteps, resolvedModulePaths);

            BsrWaveformRecorder? recorder = !string.IsNullOrWhiteSpace(context.FstOutputPath)
                ? new BsrWaveformRecorder()
                : null;

            var hostModule = new JtagHostModule(
                context.SafetyPolicy,
                context.GrantedCapabilities,
                session,
                context.Chain,
                context.Catalog,
                recorder,
                context.BoardName,
                context.IsSimulated,
                context.PinAliases,
                context.Board,
                context.CancellationToken);

            engine.Expose("jtag", hostModule);

            IReadOnlyList<Diagnostic> diagnostics = engine.Check(source, fileName);
            var errors = diagnostics.Where(d => !d.IsWarning).ToList();
            var warnings = diagnostics.Where(d => d.IsWarning).Select(Format).ToList();
            if (errors.Count > 0)
                return new JtagError.Validation(fileName, string.Join("; ", errors.Select(Format)));

            (Chunk? ast, _) = engine.Analyze(source, fileName);

            if (!CameoAnnotationExtractor.Extract(ast, fileName)
                .TryGetValue(out CameoScriptAnnotations? annotations, out JtagError? annErr))
                return annErr;

            foreach (string pin in annotations.ForbiddenPins)
                hostModule.ForbidPin(pin);

            RunResult run = engine.TryRunString(source, fileName);
            switch (run)
            {
                case RunCompleted completed:
                {
                    FstExportSummary? waveform = null;
                    if (recorder is { StepCount: > 0 } && !string.IsNullOrWhiteSpace(context.FstOutputPath))
                    {
                        if (!recorder.Export(context.FstOutputPath, context.FstScope)
                            .TryGetValue(out waveform, out JtagError? exportErr))
                            return exportErr;
                    }

                    IReadOnlyList<CameoTestAssertion> assertions = [.. hostModule.Assertions];
                    return new CameoExecutionReport(
                        completed.Values.Select(v => v.ToString() ?? "").ToList(),
                        warnings,
                        annotations,
                        assertions,
                        assertions.All(a => a.Passed),
                        trace?.BatchCount ?? 0,
                        waveform,
                        context.IsSimulated,
                        hostModule.TotalSleepMs);
                }

                case CompileFailed f:
                    return new JtagError.Validation(fileName, string.Join("; ", f.Diagnostics.Select(Format)));
                case RuntimeFailed r:
                    return new JtagError.Validation(fileName, r.Message);
                case RunAborted a:
                    return new JtagError.Cancelled($"Script aborted: {a.Reason}.");
                case RunExited e:
                    return new JtagError.Validation(fileName, $"Script called exit({e.Code}).");
                default:
                    return new JtagError.Unexpected("Unknown Cameo run result.", run.GetType().Name);
            }
        }
        catch (OperationCanceledException)
        {
            return new JtagError.Cancelled($"Cameo-JTAG script '{fileName}' was cancelled.");
        }
        catch (Exception ex)
        {
            return new JtagError.Unexpected(ex.Message, ex.GetType().Name);
        }
    }

    /// <summary>Returns the static <c>jtag.d.tl</c> type declaration prelude shipped with JTAGForge.</summary>
    public static string GetTypePrelude()
    {
        Assembly asm = typeof(CameoJtagEngine).Assembly;
        using Stream stream = asm.GetManifestResourceStream("jtag.d.tl")
            ?? throw new InvalidOperationException("Embedded jtag.d.tl prelude is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Format(Diagnostic d) => $"{d.File}({d.Line},{d.Col}): {d.Message}";

    private static IReadOnlyList<string> ResolveModulePaths(IReadOnlyList<string>? extraPaths)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfExists(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            string full = Path.GetFullPath(dir);
            if (Directory.Exists(full) && seen.Add(full))
                paths.Add(full);
        }

        // User/workspace module paths take precedence so custom chips/*.cameo override or extend built-ins.
        if (extraPaths is not null)
        {
            foreach (string p in extraPaths)
                AddIfExists(p);
        }

        // Built-in chips/ library copied alongside the assembly.
        AddIfExists(AppContext.BaseDirectory);
        return paths;
    }
}
