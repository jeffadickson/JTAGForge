using Cameo.Runtime.Syntax;
using RailwayForge;

namespace JTAGForge.CameoJtag;

/// <summary>
/// Extracts declarative <c>@board</c>, <c>@safety</c>, <c>@test</c>, and <c>@req</c> annotations from a parsed Cameo-JTAG AST
/// and merges declared safety restrictions monotonically into a <see cref="PinSafetyPolicy"/>.
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public static class CameoAnnotationExtractor
{
    /// <summary>Extracts JTAGForge annotations from <paramref name="ast"/>.</summary>
    public static Result<CameoScriptAnnotations, JtagError> Extract(Chunk? ast, string fileName)
    {
        if (ast?.Annotations is null || ast.Annotations.Count == 0)
            return CameoScriptAnnotations.Empty;

        string? board = null;
        var forbidden = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var tests = new List<CameoTestDeclaration>();
        var reqs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (SourceAnnotation ann in ast.Annotations)
        {
            switch (ann.Name.ToLowerInvariant())
            {
                case "board":
                {
                    string? name = FirstArg(ann, "name", "0");
                    if (string.IsNullOrWhiteSpace(name))
                        return new JtagError.Validation(fileName, $"@board at line {ann.Line} requires a board name.");
                    if (board is not null && !board.Equals(name, StringComparison.OrdinalIgnoreCase))
                        return new JtagError.Validation(fileName, $"Conflicting @board annotations ('{board}' vs '{name}') at line {ann.Line}.");
                    board = name;
                    break;
                }

                case "safety":
                {
                    foreach (string key in new[] { "forbid", "pins", "nets", "0" })
                    {
                        if (ann.Arguments.TryGetValue(key, out string? raw) && !string.IsNullOrWhiteSpace(raw))
                        {
                            foreach (string item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                forbidden.Add(item);
                        }
                    }

                    break;
                }

                case "test":
                {
                    string name = FirstArg(ann, "name", "0") ?? $"test_line_{ann.Line}";
                    string? req = FirstArg(ann, "req", "requirement", "id");
                    tests.Add(new CameoTestDeclaration(name, req, ann.Line));
                    if (!string.IsNullOrWhiteSpace(req))
                        reqs.Add(req);
                    break;
                }

                case "req":
                {
                    string? req = FirstArg(ann, "id", "0");
                    if (!string.IsNullOrWhiteSpace(req))
                        reqs.Add(req);
                    break;
                }
            }
        }

        return new CameoScriptAnnotations(board, [.. forbidden], tests, [.. reqs]);
    }

    /// <summary>Returns a safety policy combining <paramref name="basePolicy"/> with additional forbidden pins/nets (never weakens).</summary>
    public static PinSafetyPolicy MergeSafetyPolicy(PinSafetyPolicy basePolicy, IEnumerable<string> extraForbidden)
    {
        ArgumentNullException.ThrowIfNull(basePolicy);
        ArgumentNullException.ThrowIfNull(extraForbidden);
        return new PinSafetyPolicy(basePolicy.Forbidden.Concat(extraForbidden.Where(s => !string.IsNullOrWhiteSpace(s))));
    }

    private static string? FirstArg(SourceAnnotation ann, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (ann.Arguments.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }

        return null;
    }
}
