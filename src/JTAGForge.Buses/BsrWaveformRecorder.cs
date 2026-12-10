using Cameo.Fst;
using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>Summary of an exported waveform.</summary>
/// <param name="Path">Written file.</param>
/// <param name="Signals">Number of one-bit signals.</param>
/// <param name="Steps">Number of recorded steps.</param>
/// <param name="EndTimeNs">Time of the last step in nanoseconds.</param>
public sealed record class FstExportSummary(string Path, int Signals, int Steps, ulong EndTimeNs);

/// <summary>
/// Collects per-frame pin levels and writes them as an FST waveform (viewable in Surfer or GTKWave).
/// Recording does not depend on any GUI process.
/// <satisfies id="JF-OBS-002"/>
/// </summary>
/// <param name="stepNs">Nanoseconds between consecutive recorded frames.</param>
public sealed class BsrWaveformRecorder(ulong stepNs = 100)
{
    private readonly List<string> signals = [];
    private readonly List<Dictionary<string, bool>> steps = [];

    /// <summary>Number of recorded steps.</summary>
    public int StepCount => steps.Count;

    /// <summary>Signal names in first-seen order.</summary>
    public IReadOnlyList<string> Signals => signals;

    /// <summary>Records the level of each named signal for the next time step.</summary>
    public void AddStep(IReadOnlyDictionary<string, bool> levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        foreach (string name in levels.Keys)
        {
            if (!signals.Contains(name))
                signals.Add(name);
        }

        steps.Add(new Dictionary<string, bool>(levels));
    }

    /// <summary>Writes the recording to <paramref name="path"/> under a scope named <paramref name="scope"/>.</summary>
    public Result<FstExportSummary, JtagError> Export(string path, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (steps.Count == 0)
            return new JtagError.Validation("waveform", "Nothing was recorded.");
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (dir is not null)
                Directory.CreateDirectory(dir);

            using var writer = new FstWriter(path, -9, "JTAGForge");
            writer.PushScope(scope);
            int[] handles = [.. signals.Select(s => writer.AddVariable(s, 1, FstVarType.Wire))];
            writer.PopScope();

            for (int i = 0; i < steps.Count; i++)
            {
                writer.SetTime((ulong)i * stepNs);
                for (int s = 0; s < signals.Count; s++)
                {
                    if (steps[i].TryGetValue(signals[s], out bool level))
                        writer.Emit(handles[s], level ? "1"u8 : "0"u8);
                }
            }

            return new FstExportSummary(path, signals.Count, steps.Count, (ulong)(steps.Count - 1) * stepNs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return new JtagError.Validation("waveform", $"Waveform could not be written: {ex.Message}");
        }
    }
}
