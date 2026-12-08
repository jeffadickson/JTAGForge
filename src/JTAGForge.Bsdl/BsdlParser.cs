using System.Globalization;
using System.Text;
using RailwayForge;

namespace JTAGForge.Bsdl;

/// <summary>
/// Clean-room IEEE 1149.1 / 1149.6 BSDL parser (VHDL subset) producing an immutable <see cref="BsdlModel"/>.
/// <satisfies id="JF-BSDL-001"/>
/// <satisfies id="JF-BSDL-002"/>
/// </summary>
public static class BsdlParser
{
    private const int MaxFileBytes = 4 * 1024 * 1024;

    /// <summary>Reads (bounded) and parses a BSDL file.</summary>
    public static Result<BsdlModel, JtagError> ParseFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return new JtagError.Validation("path", $"BSDL file '{path}' was not found.");
            if (info.Length > MaxFileBytes)
                return new JtagError.Validation("path", $"BSDL file exceeds {MaxFileBytes} bytes.");
            return Parse(File.ReadAllText(path));
        }
        catch (IOException ex)
        {
            return new JtagError.Validation("path", $"BSDL file could not be read: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return new JtagError.Validation("path", $"BSDL file could not be read: {ex.Message}");
        }
    }

    /// <summary>Parses BSDL text. Never throws for malformed input.</summary>
    public static Result<BsdlModel, JtagError> Parse(string bsdlText)
    {
        ArgumentNullException.ThrowIfNull(bsdlText);
        if (bsdlText.Length > MaxFileBytes)
            return new JtagError.Validation("bsdl", $"BSDL text exceeds {MaxFileBytes} characters.");

        try
        {
            if (!BsdlLexer.Tokenize(bsdlText).TryGetValue(out IReadOnlyList<BsdlToken>? tokens, out JtagError? lexError))
                return lexError;
            return ParseTokens(tokens);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new JtagError.BsdlParse(1, 1, $"Internal parser fault: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private sealed class Statement(List<BsdlToken> tokens)
    {
        public List<BsdlToken> Tokens { get; } = tokens;
        public BsdlToken First => Tokens[0];
        public string Keyword => Tokens[0].Kind == BsdlTokenKind.Identifier ? Tokens[0].Text.ToLowerInvariant() : "";
    }

    private static Result<BsdlModel, JtagError> ParseTokens(IReadOnlyList<BsdlToken> tokens)
    {
        // Split into statements at top-level ';'.
        var statements = new List<Statement>();
        var current = new List<BsdlToken>();
        int depth = 0;
        foreach (BsdlToken t in tokens)
        {
            if (t.Kind == BsdlTokenKind.Punct)
            {
                if (t.Text == "(") depth++;
                else if (t.Text == ")" && depth > 0) depth--;
                else if (t.Text == ";" && depth == 0)
                {
                    if (current.Count > 0) statements.Add(new Statement(current));
                    current = [];
                    continue;
                }
            }

            current.Add(t);
        }

        if (current.Count > 0) statements.Add(new Statement(current));

        string? entity = null;
        string? physicalPinMapName = null;
        bool uses1149_6 = false;
        var ports = new List<BsdlPort>();
        var constants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var attrs = new Dictionary<string, List<BsdlToken>>(StringComparer.OrdinalIgnoreCase);
        var attrTokenStart = new Dictionary<string, BsdlToken>(StringComparer.OrdinalIgnoreCase);

        foreach (Statement raw in statements)
        {
            Statement st = raw;
            // 'entity NAME is' has no terminating ';' of its own, so peel it off the first statement after it.
            if (entity is null && st.Keyword == "entity")
            {
                if (st.Tokens.Count < 3 || st.Tokens[1].Kind != BsdlTokenKind.Identifier
                    || !string.Equals(st.Tokens[2].Text, "is", StringComparison.OrdinalIgnoreCase))
                    return new JtagError.BsdlParse(st.First.Line, st.First.Column, "Malformed entity header; expected 'entity <name> is'.");
                entity = st.Tokens[1].Text;
                if (st.Tokens.Count == 3)
                    continue;
                st = new Statement(st.Tokens.GetRange(3, st.Tokens.Count - 3));
            }

            switch (st.Keyword)
            {
                case "use":
                    if (st.Tokens.Any(t => t.Kind == BsdlTokenKind.Identifier && t.Text.Contains("1149_6", StringComparison.OrdinalIgnoreCase)))
                        uses1149_6 = true;
                    break;
                case "generic":
                {
                    int assign = st.Tokens.FindIndex(t => t.Text == ":=");
                    if (assign >= 0 && assign + 1 < st.Tokens.Count && st.Tokens[assign + 1].Kind == BsdlTokenKind.String)
                    {
                        int nameIdx = st.Tokens.FindIndex(t => string.Equals(t.Text, "PHYSICAL_PIN_MAP", StringComparison.OrdinalIgnoreCase));
                        if (nameIdx >= 0)
                            physicalPinMapName = st.Tokens[assign + 1].Text;
                    }

                    break;
                }

                case "port":
                {
                    Result<Unit, JtagError> r = ParsePorts(st, ports);
                    if (r.TryGetError(out JtagError? portError))
                        return portError;
                    break;
                }

                case "constant":
                {
                    int assign = st.Tokens.FindIndex(t => t.Text == ":=");
                    if (assign > 1 && st.Tokens[1].Kind == BsdlTokenKind.Identifier)
                        constants[st.Tokens[1].Text] = Concat(st.Tokens.Skip(assign + 1));
                    break;
                }

                case "attribute":
                {
                    // attribute NAME of ENTITY : entity is VALUE
                    int isIdx = st.Tokens.FindIndex(t => t.Kind == BsdlTokenKind.Identifier
                        && string.Equals(t.Text, "is", StringComparison.OrdinalIgnoreCase));
                    if (st.Tokens.Count >= 2 && st.Tokens[1].Kind == BsdlTokenKind.Identifier && isIdx > 0)
                    {
                        string name = st.Tokens[1].Text;
                        attrs[name] = st.Tokens.GetRange(isIdx + 1, st.Tokens.Count - isIdx - 1);
                        attrTokenStart[name] = st.Tokens[1];
                    }

                    break;
                }

                case "end":
                    break;
            }
        }

        if (entity is null)
            return new JtagError.BsdlParse(1, 1, "Missing 'entity <name> is' declaration.");

        // INSTRUCTION_LENGTH
        if (!attrs.TryGetValue("INSTRUCTION_LENGTH", out List<BsdlToken>? irTokens)
            || irTokens.Count == 0 || irTokens[0].Kind != BsdlTokenKind.Integer
            || !int.TryParse(irTokens[0].Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int irLen)
            || irLen < 2 || irLen > 64)
        {
            BsdlToken at = attrTokenStart.GetValueOrDefault("INSTRUCTION_LENGTH");
            return new JtagError.BsdlParse(at.Line == 0 ? 1 : at.Line, at.Column == 0 ? 1 : at.Column,
                "Missing or invalid INSTRUCTION_LENGTH (expected 2..64).");
        }

        // BOUNDARY_LENGTH
        if (!attrs.TryGetValue("BOUNDARY_LENGTH", out List<BsdlToken>? blTokens)
            || blTokens.Count == 0 || blTokens[0].Kind != BsdlTokenKind.Integer
            || !int.TryParse(blTokens[0].Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int boundaryLen)
            || boundaryLen <= 0 || boundaryLen > 1_000_000)
        {
            BsdlToken at = attrTokenStart.GetValueOrDefault("BOUNDARY_LENGTH");
            return new JtagError.BsdlParse(at.Line == 0 ? 1 : at.Line, at.Column == 0 ? 1 : at.Column,
                "Missing or invalid BOUNDARY_LENGTH.");
        }

        // IDCODE_REGISTER
        BsdlIdCode? idCode = null;
        if (attrs.TryGetValue("IDCODE_REGISTER", out List<BsdlToken>? idTokens))
        {
            string pattern = Concat(idTokens);
            if (pattern.Length != 32)
            {
                BsdlToken at = attrTokenStart["IDCODE_REGISTER"];
                return new JtagError.BsdlParse(at.Line, at.Column, "IDCODE_REGISTER must be exactly 32 bits.");
            }

            uint value = 0, mask = 0;
            foreach (char ch in pattern)
            {
                value <<= 1;
                mask <<= 1;
                char u = char.ToUpperInvariant(ch);
                if (u == '1') { value |= 1; mask |= 1; }
                else if (u == '0') { mask |= 1; }
                else if (u != 'X')
                {
                    BsdlToken at = attrTokenStart["IDCODE_REGISTER"];
                    return new JtagError.BsdlParse(at.Line, at.Column, $"Invalid IDCODE_REGISTER bit '{ch}'.");
                }
            }

            idCode = new BsdlIdCode(value, mask, pattern.ToUpperInvariant());
        }

        // INSTRUCTION_OPCODE
        var instructions = new List<BsdlInstruction>();
        if (attrs.TryGetValue("INSTRUCTION_OPCODE", out List<BsdlToken>? opTokens))
        {
            foreach (string entry in SplitTopLevel(Concat(opTokens)))
            {
                int lp = entry.IndexOf('(');
                int rp = entry.LastIndexOf(')');
                BsdlToken at = attrTokenStart["INSTRUCTION_OPCODE"];
                if (lp <= 0 || rp <= lp)
                    return new JtagError.BsdlParse(at.Line, at.Column, $"Malformed INSTRUCTION_OPCODE entry '{entry}'.");
                string[] names = entry[..lp].Trim().Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                string[] alternatives = entry[(lp + 1)..rp].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (names.Length == 0 || alternatives.Length == 0)
                    return new JtagError.BsdlParse(at.Line, at.Column, $"Malformed INSTRUCTION_OPCODE entry '{entry}'.");
                // Several alternative opcodes may be listed; the first is used for shifting.
                foreach (string name in names)
                    instructions.Add(new BsdlInstruction(name.ToUpperInvariant(), alternatives[0].ToUpperInvariant()));
            }
        }

        // BOUNDARY_REGISTER
        var cells = new List<BsdlCell>();
        if (attrs.TryGetValue("BOUNDARY_REGISTER", out List<BsdlToken>? brTokens))
        {
            BsdlToken at = attrTokenStart["BOUNDARY_REGISTER"];
            foreach (string entry in SplitTopLevel(Concat(brTokens)))
            {
                Result<BsdlCell, JtagError> cell = ParseCell(entry, at);
                if (!cell.TryGetValue(out BsdlCell? parsed, out JtagError? cellError))
                    return cellError;
                cells.Add(parsed);
            }

            cells.Sort((a, b) => a.Index.CompareTo(b.Index));
            if (cells.Count != boundaryLen)
            {
                return new JtagError.BsdlParse(at.Line, at.Column,
                    $"BOUNDARY_LENGTH {boundaryLen} does not match {cells.Count} parsed BOUNDARY_REGISTER cells.");
            }
        }
        else
        {
            BsdlToken at = attrTokenStart.GetValueOrDefault("BOUNDARY_LENGTH");
            return new JtagError.BsdlParse(at.Line == 0 ? 1 : at.Line, at.Column == 0 ? 1 : at.Column,
                "Missing BOUNDARY_REGISTER attribute.");
        }

        // Pin map
        string? pinMapText = null;
        if (physicalPinMapName is not null && constants.TryGetValue(physicalPinMapName, out string? selected))
            pinMapText = selected;
        else if (attrs.TryGetValue("PIN_MAP_STRING", out List<BsdlToken>? pmTokens))
            pinMapText = Concat(pmTokens);
        else if (attrs.TryGetValue("PIN_MAP", out List<BsdlToken>? pmRef))
        {
            string literal = Concat(pmRef);
            if (literal.Length > 0)
                pinMapText = literal;
            else if (pmRef.Count == 1 && constants.TryGetValue(pmRef[0].Text, out string? viaRef))
                pinMapText = viaRef;
        }

        if (pinMapText is null && constants.Count == 1)
            pinMapText = constants.Values.First();

        Dictionary<string, string> pinMap = pinMapText is null ? [] : BuildPinMap(pinMapText, ports);

        string? capture = attrs.TryGetValue("INSTRUCTION_CAPTURE", out List<BsdlToken>? capTokens) ? Concat(capTokens) : null;
        List<string>? warnings = attrs.TryGetValue("DESIGN_WARNING", out List<BsdlToken>? dwTokens) ? [Concat(dwTokens)] : null;
        bool supports1149_6 = uses1149_6 || cells.Any(c => c.CellType.StartsWith("AC_", StringComparison.OrdinalIgnoreCase));

        var model = new BsdlModel(
            entity, boundaryLen, instructions, cells, pinMap,
            irLen, idCode, capture, physicalPinMapName, ports, warnings, supports1149_6);

        Result<BsdlModel, IReadOnlyList<JtagError>> validated = BsdlValidator.Validate(model);
        if (validated.TryGetValue(out BsdlModel? ok, out IReadOnlyList<JtagError>? problems))
            return ok;
        return new JtagError.Validation("bsdl", string.Join("; ", problems.Select(p => p.Message)));
    }

    private static Result<Unit, JtagError> ParsePorts(Statement st, List<BsdlPort> ports)
    {
        int open = st.Tokens.FindIndex(t => t.Text == "(");
        if (open < 0)
            return new JtagError.BsdlParse(st.First.Line, st.First.Column, "Malformed port clause; expected '('.");

        // Drop the outer parentheses and split declarations at depth-0 ';' (the outer ';' was consumed by statement splitting
        // only at depth 0, so inner ';' separators are still present inside the parenthesised clause).
        var decls = new List<List<BsdlToken>>();
        var cur = new List<BsdlToken>();
        int depth = 0;
        for (int i = open + 1; i < st.Tokens.Count; i++)
        {
            BsdlToken t = st.Tokens[i];
            if (t.Text == "(") depth++;
            if (t.Text == ")")
            {
                if (depth == 0) break;
                depth--;
            }

            if (t.Text == ";" && depth == 0)
            {
                if (cur.Count > 0) decls.Add(cur);
                cur = [];
                continue;
            }

            cur.Add(t);
        }

        if (cur.Count > 0) decls.Add(cur);

        foreach (List<BsdlToken> d in decls)
        {
            int colon = d.FindIndex(t => t.Text == ":");
            if (colon <= 0 || colon + 2 > d.Count)
                return new JtagError.BsdlParse(d[0].Line, d[0].Column, "Malformed port declaration; expected 'names : direction type'.");

            var names = d.Take(colon).Where(t => t.Kind == BsdlTokenKind.Identifier).Select(t => t.Text).ToList();
            BsdlToken dirTok = d[colon + 1];
            BsdlPortDirection? dir = dirTok.Text.ToLowerInvariant() switch
            {
                "in" => BsdlPortDirection.In,
                "out" => BsdlPortDirection.Out,
                "inout" => BsdlPortDirection.InOut,
                "buffer" => BsdlPortDirection.Buffer,
                "linkage" => BsdlPortDirection.Linkage,
                _ => null,
            };
            if (dir is null)
                return new JtagError.BsdlParse(dirTok.Line, dirTok.Column, $"Unknown port direction '{dirTok.Text}'.");

            bool isVector = false;
            int left = 0, right = 0;
            int lp = d.FindIndex(colon + 2, t => t.Text == "(");
            if (lp >= 0)
            {
                // ( <int> downto|to <int> )
                var ints = d.Skip(lp).Where(t => t.Kind == BsdlTokenKind.Integer).ToList();
                if (ints.Count < 2
                    || !int.TryParse(ints[0].Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out left)
                    || !int.TryParse(ints[1].Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out right))
                {
                    return new JtagError.BsdlParse(d[lp].Line, d[lp].Column, "Malformed vector range.");
                }

                isVector = true;
            }

            foreach (string n in names)
                ports.Add(new BsdlPort(n, dir.Value, isVector, left, right));
        }

        return Unit.Value;
    }

    private static Result<BsdlCell, JtagError> ParseCell(string entry, BsdlToken at)
    {
        int lp = entry.IndexOf('(');
        int rp = entry.LastIndexOf(')');
        if (lp <= 0 || rp <= lp)
            return new JtagError.BsdlParse(at.Line, at.Column, $"Malformed BOUNDARY_REGISTER entry '{entry}'.");
        if (!int.TryParse(entry[..lp].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) || index < 0)
            return new JtagError.BsdlParse(at.Line, at.Column, $"Invalid boundary cell index '{entry[..lp].Trim()}'.");

        string[] p = entry[(lp + 1)..rp].Split(',', StringSplitOptions.TrimEntries);
        if (p.Length != 4 && p.Length != 7)
            return new JtagError.BsdlParse(at.Line, at.Column, $"Boundary cell {index} must have 4 or 7 fields, found {p.Length}.");

        string cellType = p[0].ToUpperInvariant();
        string port = p[1];
        BsdlCellFunction? function = p[2].ToLowerInvariant() switch
        {
            "input" => cellType.StartsWith("AC_", StringComparison.Ordinal) ? BsdlCellFunction.AcInput : BsdlCellFunction.Input,
            "output2" => cellType.StartsWith("AC_", StringComparison.Ordinal) ? BsdlCellFunction.AcOutput : BsdlCellFunction.Output2,
            "output3" => cellType.StartsWith("AC_", StringComparison.Ordinal) ? BsdlCellFunction.AcOutput : BsdlCellFunction.Output3,
            "control" => BsdlCellFunction.Control,
            "controlr" => BsdlCellFunction.Controlr,
            "internal" => BsdlCellFunction.Internal,
            "bidir" => BsdlCellFunction.Bidir,
            "observe_only" => BsdlCellFunction.ObserveOnly,
            "clock" => BsdlCellFunction.Clock,
            _ => null,
        };
        if (function is null)
            return new JtagError.BsdlParse(at.Line, at.Column, $"Unknown cell function '{p[2]}' in cell {index}.");
        if (p[3].Length != 1 || "01xX".IndexOf(p[3][0]) < 0)
            return new JtagError.BsdlParse(at.Line, at.Column, $"Invalid safe value '{p[3]}' in cell {index}.");

        int? control = null;
        char? disable = null;
        string? result = null;
        if (p.Length == 7)
        {
            if (!int.TryParse(p[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) || c < 0)
                return new JtagError.BsdlParse(at.Line, at.Column, $"Invalid control cell '{p[4]}' in cell {index}.");
            if (p[5].Length != 1 || "01".IndexOf(p[5][0]) < 0)
                return new JtagError.BsdlParse(at.Line, at.Column, $"Invalid disable value '{p[5]}' in cell {index}.");
            control = c;
            disable = p[5][0];
            result = p[6];
        }

        return new BsdlCell(index, cellType, port, function.Value, char.ToUpperInvariant(p[3][0]), control, disable, result);
    }

    private static Dictionary<string, string> BuildPinMap(string text, List<BsdlPort> ports)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in SplitTopLevel(text))
        {
            int colon = entry.IndexOf(':');
            if (colon <= 0) continue;
            string port = entry[..colon].Trim();
            string rhs = entry[(colon + 1)..].Trim();
            if (rhs.StartsWith('(') && rhs.EndsWith(')'))
            {
                string[] pins = rhs[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                BsdlPort? decl = ports.FirstOrDefault(p => string.Equals(p.Name, port, StringComparison.OrdinalIgnoreCase));
                int left = decl?.Msb ?? 0;
                int step = decl is null || decl.Msb <= decl.Lsb ? 1 : -1;
                for (int i = 0; i < pins.Length; i++)
                    map[$"{port}({left + step * i})"] = pins[i];
            }
            else if (rhs.Length > 0)
            {
                map[port] = rhs;
            }
        }

        return map;
    }

    private static string Concat(IEnumerable<BsdlToken> tokens)
    {
        var sb = new StringBuilder();
        foreach (BsdlToken t in tokens)
        {
            if (t.Kind == BsdlTokenKind.String)
                sb.Append(t.Text);
        }

        return sb.ToString();
    }

    private static List<string> SplitTopLevel(string input)
    {
        var items = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (c == ',' && depth == 0)
            {
                string slice = input[start..i].Trim();
                if (slice.Length > 0) items.Add(slice);
                start = i + 1;
            }
        }

        if (start < input.Length)
        {
            string tail = input[start..].Trim();
            if (tail.Length > 0) items.Add(tail);
        }

        return items;
    }
}
