namespace JTAGForge.Bsdl;

/// <summary>Function of a boundary-scan cell per IEEE 1149.1 / 1149.6.</summary>
public enum BsdlCellFunction
{
    /// <summary>Input cell.</summary>
    Input,

    /// <summary>Two-state output cell.</summary>
    Output2,

    /// <summary>Three-state output cell.</summary>
    Output3,

    /// <summary>Output-enable control cell.</summary>
    Control,

    /// <summary>Output-enable control cell with reset value.</summary>
    Controlr,

    /// <summary>Internal cell.</summary>
    Internal,

    /// <summary>Bidirectional cell.</summary>
    Bidir,

    /// <summary>Observe-only cell.</summary>
    ObserveOnly,

    /// <summary>Clock cell.</summary>
    Clock,

    /// <summary>IEEE 1149.6 AC-coupled input cell.</summary>
    AcInput,

    /// <summary>IEEE 1149.6 AC-coupled output cell.</summary>
    AcOutput,
}

/// <summary>Direction of a BSDL port.</summary>
public enum BsdlPortDirection
{
    /// <summary>Input port.</summary>
    In,

    /// <summary>Output port.</summary>
    Out,

    /// <summary>Bidirectional port.</summary>
    InOut,

    /// <summary>Buffer port.</summary>
    Buffer,

    /// <summary>Linkage (power, ground, unconnected) port.</summary>
    Linkage,
}

/// <summary>One BSDL port declaration.</summary>
/// <param name="Name">Port name.</param>
/// <param name="Direction">Port direction.</param>
/// <param name="IsVector">True for <c>bit_vector</c> ports.</param>
/// <param name="Msb">Left bound of the declared range (0 for scalars).</param>
/// <param name="Lsb">Right bound of the declared range (0 for scalars).</param>
public sealed record class BsdlPort(string Name, BsdlPortDirection Direction, bool IsVector, int Msb, int Lsb);

/// <summary>The IDCODE_REGISTER pattern with don't-care bits.</summary>
/// <param name="Value">Value of the defined bits.</param>
/// <param name="Mask">Mask of the defined (non-X) bits.</param>
/// <param name="Pattern">Original 32-character <c>0</c>/<c>1</c>/<c>X</c> pattern, MSB first.</param>
public sealed record class BsdlIdCode(uint Value, uint Mask, string Pattern)
{
    /// <summary>Whether <paramref name="observed"/> matches the defined bits.</summary>
    public bool Matches(uint observed) => (observed & Mask) == (Value & Mask);
}

/// <summary>One BOUNDARY_REGISTER cell.</summary>
/// <param name="Index">Cell number in the boundary register (cell 0 is nearest TDO).</param>
/// <param name="CellType">Cell type name, for example <c>BC_1</c>.</param>
/// <param name="Port">Port the cell belongs to (or <c>*</c> for internal cells).</param>
/// <param name="Function">Cell function.</param>
/// <param name="SafeValue">Safe value (<c>0</c>, <c>1</c> or <c>X</c>).</param>
/// <param name="ControlCell">Index of the controlling cell for three-state or bidirectional cells.</param>
/// <param name="DisableValue">Value of the control cell that disables the output.</param>
/// <param name="DisableResult">Output state when disabled (for example <c>Z</c>).</param>
public sealed record class BsdlCell(
    int Index,
    string CellType,
    string Port,
    BsdlCellFunction Function,
    char SafeValue,
    int? ControlCell = null,
    char? DisableValue = null,
    string? DisableResult = null);

/// <summary>A TAP instruction and its opcode.</summary>
/// <param name="Name">Instruction name, for example <c>EXTEST</c>.</param>
/// <param name="Opcode">Opcode bit string, MSB first, for example <c>000000</c>.</param>
public sealed record class BsdlInstruction(string Name, string Opcode);

/// <summary>
/// Immutable parsed BSDL device description.
/// <satisfies id="JF-BSDL-001"/>
/// </summary>
/// <param name="Entity">VHDL entity name.</param>
/// <param name="BoundaryLength">Length of the boundary register.</param>
/// <param name="Instructions">TAP instructions.</param>
/// <param name="Cells">Boundary register cells.</param>
/// <param name="PinMap">Port to package pin mapping; vector ports use keys such as <c>IO(3)</c>.</param>
/// <param name="InstructionLength">Instruction register length (0 when unknown).</param>
/// <param name="IdCode">IDCODE register pattern, if declared.</param>
/// <param name="InstructionCapture">INSTRUCTION_CAPTURE pattern, if declared.</param>
/// <param name="PhysicalPinMap">Selected package pin map name, if declared.</param>
/// <param name="Ports">Declared ports.</param>
/// <param name="DesignWarnings">DESIGN_WARNING text, if declared.</param>
/// <param name="Supports1149_6">True when the file uses IEEE 1149.6 constructs.</param>
public sealed record class BsdlModel(
    string Entity,
    int BoundaryLength,
    IReadOnlyList<BsdlInstruction> Instructions,
    IReadOnlyList<BsdlCell> Cells,
    IReadOnlyDictionary<string, string> PinMap,
    int InstructionLength = 0,
    BsdlIdCode? IdCode = null,
    string? InstructionCapture = null,
    string? PhysicalPinMap = null,
    IReadOnlyList<BsdlPort>? Ports = null,
    IReadOnlyList<string>? DesignWarnings = null,
    bool Supports1149_6 = false)
{
    /// <summary>
    /// Looks up an instruction opcode as an LSB-first value suitable for shifting into the IR.
    /// BSDL writes opcodes MSB-left; <c>X</c> bits are treated as 0.
    /// </summary>
    public bool TryGetOpcode(string instructionName, out ulong opcode)
    {
        opcode = 0;
        foreach (BsdlInstruction i in Instructions)
        {
            if (!string.Equals(i.Name, instructionName, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (char c in i.Opcode)
                opcode = (opcode << 1) | (c == '1' ? 1UL : 0UL);
            return true;
        }

        return false;
    }
}
