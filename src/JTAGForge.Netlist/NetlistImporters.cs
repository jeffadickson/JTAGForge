using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RailwayForge;

namespace JTAGForge.Netlist;

/// <summary>
/// Clean-room netlist importers: a simple board JSON schema, IPC-D-356 and KiCad netlist (S-expression) files.
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public static partial class NetlistImporters
{
    private const int MaxChars = 8 * 1024 * 1024;

    [GeneratedRegex(@"^(GND[A-Z0-9]*|AGND|DGND|PGND|EARTH|VSS[A-Z0-9]*)$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GroundRegex();

    [GeneratedRegex(@"^(VCC|VDD|VIN|VBAT|VBUS|VREF|VCORE|VIO)[A-Z0-9_]*$|^\d+V\d*$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PowerRegex();

    [GeneratedRegex(@"^(NC\d*|N/C|NC_.*|UNCONNECTED[-_(].*)$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NoConnectRegex();

    /// <summary>Classifies a net by its name (ground, power, no-connect, otherwise signal).</summary>
    public static NetKind ClassifyNet(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return NetKind.Signal;
        string n = name.Trim();
        if (n.StartsWith('/'))
            n = n[(n.LastIndexOf('/') + 1)..];
        n = n.TrimStart('+', '-');
        try
        {
            if (NoConnectRegex().IsMatch(n)) return NetKind.NoConnect;
            if (GroundRegex().IsMatch(n)) return NetKind.Ground;
            if (PowerRegex().IsMatch(n)) return NetKind.Power;
        }
        catch (RegexMatchTimeoutException)
        {
            return NetKind.Signal;
        }

        return NetKind.Signal;
    }

    private static BoardNetlist Build(string board, IEnumerable<(string Net, string Ref, string Pin)> rows, IReadOnlyDictionary<string, (string Part, string? Package)>? parts = null)
    {
        var nets = new Dictionary<string, List<NetPinRef>>(StringComparer.OrdinalIgnoreCase);
        var refs = new Dictionary<string, BoardComponent>(StringComparer.OrdinalIgnoreCase);
        foreach ((string net, string rd, string pin) in rows)
        {
            if (!nets.TryGetValue(net, out List<NetPinRef>? list))
                nets[net] = list = [];
            list.Add(new NetPinRef(rd, pin));
            if (!refs.ContainsKey(rd))
            {
                (string part, string? package) = parts is not null && parts.TryGetValue(rd, out var p) ? p : ("", null);
                refs[rd] = new BoardComponent(rd, part, package);
            }
        }

        if (parts is not null)
        {
            foreach ((string rd, (string part, string? package)) in parts)
                refs.TryAdd(rd, new BoardComponent(rd, part, package));
        }

        return new BoardNetlist(
            board,
            [.. refs.Values],
            [.. nets.Select(kv => new BoardNet(kv.Key, ClassifyNet(kv.Key), kv.Value))]);
    }

    /// <summary>
    /// Parses the board JSON schema <c>{"board":"..","components":[{"refdes","part","package"}],"nets":[{"name","pins":["U1.L14"]}]}</c>.
    /// </summary>
    public static Result<BoardNetlist, JtagError> ParsePcbForgeJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxChars)
            return new JtagError.Validation("netlist", "Netlist JSON is too large.");
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("nets", out JsonElement netsEl) || netsEl.ValueKind != JsonValueKind.Array)
                return new JtagError.Validation("netlist", "Netlist JSON needs a 'nets' array.");

            var parts = new Dictionary<string, (string, string?)>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("components", out JsonElement comps) && comps.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement c in comps.EnumerateArray())
                {
                    string? rd = c.TryGetProperty("refdes", out JsonElement r) ? r.GetString() : null;
                    if (string.IsNullOrWhiteSpace(rd))
                        return new JtagError.Validation("netlist", "Every component needs a 'refdes'.");
                    parts[rd] = (c.TryGetProperty("part", out JsonElement pt) ? pt.GetString() ?? "" : "",
                        c.TryGetProperty("package", out JsonElement pk) ? pk.GetString() : null);
                }
            }

            var rows = new List<(string, string, string)>();
            foreach (JsonElement n in netsEl.EnumerateArray())
            {
                string? name = n.TryGetProperty("name", out JsonElement ne) ? ne.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                    return new JtagError.Validation("netlist", "Every net needs a 'name'.");
                if (!n.TryGetProperty("pins", out JsonElement pins) || pins.ValueKind != JsonValueKind.Array)
                    return new JtagError.Validation("netlist", $"Net '{name}' needs a 'pins' array.");
                foreach (JsonElement pin in pins.EnumerateArray())
                {
                    string? text = pin.GetString();
                    int dot = text?.IndexOf('.') ?? -1;
                    if (text is null || dot <= 0 || dot == text.Length - 1)
                        return new JtagError.Validation("netlist", $"Pin '{text}' on net '{name}' must look like 'U1.L14'.");
                    rows.Add((name, text[..dot], text[(dot + 1)..]));
                }
            }

            string board = root.TryGetProperty("board", out JsonElement b) ? b.GetString() ?? "board" : "board";
            return Build(board, rows, parts);
        }
        catch (JsonException ex)
        {
            return new JtagError.Validation("netlist", $"Invalid netlist JSON: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            return new JtagError.Validation("netlist", $"Invalid netlist JSON value: {ex.Message}");
        }
    }

    /// <summary>Parses IPC-D-356 test records (<c>317</c> through-hole and <c>327</c> surface-mount).</summary>
    public static Result<BoardNetlist, JtagError> ParseIpcD356(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxChars)
            return new JtagError.Validation("netlist", "IPC-D-356 text is too large.");

        var rows = new List<(string, string, string)>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length < 27 || line[..3] is not ("317" or "327"))
                continue;
            string net = line.Substring(3, Math.Min(14, line.Length - 3)).Trim();
            string rd = line.Substring(20, Math.Min(6, line.Length - 20)).Trim();
            string pin = line[26..Math.Min(31, line.Length)].Trim().TrimStart('-').Trim();
            if (net.Length == 0 || rd.Length == 0 || pin.Length == 0 || rd.Equals("VIA", StringComparison.OrdinalIgnoreCase))
                continue;
            rows.Add((net, rd, pin));
        }

        return rows.Count == 0
            ? new JtagError.Validation("netlist", "No IPC-D-356 317/327 records were found.")
            : Build("ipc-d-356", rows);
    }

    private sealed class SNode
    {
        public string? Atom { get; init; }
        public List<SNode>? Items { get; init; }
        public string? Head => Items is { Count: > 0 } && Items[0].Atom is { } a ? a : null;
        public IEnumerable<SNode> Children(string head) => Items?.Where(i => i.Head == head) ?? [];
        public string? Value(string head) => Children(head).FirstOrDefault()?.Items?.ElementAtOrDefault(1)?.Atom;
    }

    private static Result<SNode, JtagError> ParseSExpr(string text)
    {
        var stack = new Stack<List<SNode>>();
        List<SNode> current = [];
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '(')
            {
                if (stack.Count >= 64)
                    return new JtagError.Validation("netlist", "KiCad netlist nesting is too deep.");
                stack.Push(current);
                current = [];
                i++;
            }
            else if (c == ')')
            {
                if (stack.Count == 0)
                    return new JtagError.Validation("netlist", $"Unbalanced ')' at offset {i}.");
                var node = new SNode { Items = current };
                current = stack.Pop();
                current.Add(node);
                i++;
            }
            else if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                bool closed = false;
                while (i < text.Length)
                {
                    if (text[i] == '\\' && i + 1 < text.Length) { sb.Append(text[i + 1]); i += 2; continue; }
                    if (text[i] == '"') { closed = true; i++; break; }
                    sb.Append(text[i++]);
                }

                if (!closed)
                    return new JtagError.Validation("netlist", "Unterminated string in KiCad netlist.");
                current.Add(new SNode { Atom = sb.ToString() });
            }
            else
            {
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('(' or ')')) i++;
                current.Add(new SNode { Atom = text[start..i] });
            }
        }

        if (stack.Count != 0)
            return new JtagError.Validation("netlist", "Unbalanced '(' in KiCad netlist.");
        return current.Count == 1 ? current[0] : new JtagError.Validation("netlist", "KiCad netlist needs exactly one top-level expression.");
    }

    /// <summary>Parses a KiCad netlist export (<c>(export (components ..) (nets ..))</c>).</summary>
    public static Result<BoardNetlist, JtagError> ParseKiCadNetlist(string sexp)
    {
        ArgumentNullException.ThrowIfNull(sexp);
        if (sexp.Length > MaxChars)
            return new JtagError.Validation("netlist", "KiCad netlist is too large.");
        if (!ParseSExpr(sexp).TryGetValue(out SNode? root, out JtagError? error))
            return error;
        if (root.Head != "export")
            return new JtagError.Validation("netlist", "KiCad netlist must start with '(export'.");

        var parts = new Dictionary<string, (string, string?)>(StringComparer.OrdinalIgnoreCase);
        foreach (SNode comp in root.Children("components").SelectMany(c => c.Children("comp")))
        {
            string? rd = comp.Value("ref");
            if (!string.IsNullOrWhiteSpace(rd))
                parts[rd] = (comp.Value("value") ?? "", comp.Value("footprint"));
        }

        var rows = new List<(string, string, string)>();
        foreach (SNode net in root.Children("nets").SelectMany(n => n.Children("net")))
        {
            string? name = net.Value("name");
            if (string.IsNullOrWhiteSpace(name))
                return new JtagError.Validation("netlist", "A KiCad net has no name.");
            foreach (SNode node in net.Children("node"))
            {
                string? rd = node.Value("ref");
                string? pin = node.Value("pin");
                if (string.IsNullOrWhiteSpace(rd) || string.IsNullOrWhiteSpace(pin))
                    return new JtagError.Validation("netlist", $"A node on net '{name}' needs both ref and pin.");
                rows.Add((name, rd, pin));
            }
        }

        return rows.Count == 0
            ? new JtagError.Validation("netlist", "The KiCad netlist contains no connected nodes.")
            : Build("kicad", rows, parts);
    }

    /// <summary>Parses a netlist of the given <paramref name="format"/>: <c>pcbforge</c>, <c>ipc356</c> or <c>kicad</c>.</summary>
    public static Result<BoardNetlist, JtagError> Parse(string format, string source) =>
        (format ?? "").ToLowerInvariant() switch
        {
            "pcbforge" or "json" => ParsePcbForgeJson(source),
            "ipc356" or "ipc-d-356" => ParseIpcD356(source),
            "kicad" => ParseKiCadNetlist(source),
            _ => new JtagError.Validation("format", $"Unknown netlist format '{format}'. Use pcbforge, ipc356 or kicad."),
        };
}
