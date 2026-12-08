namespace JTAGForge.Bsdl;

/// <summary>Function of a boundary-scan cell per IEEE 1149.1.</summary>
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
}

/// <summary>One BOUNDARY_REGISTER cell.</summary>
/// <param name="Index">Cell number in the boundary register.</param>
/// <param name="CellType">Cell type name, for example <c>BC_1</c>.</param>
/// <param name="Port">Port the cell belongs to (or <c>*</c> for internal cells).</param>
/// <param name="Function">Cell function.</param>
/// <param name="SafeValue">Safe value (<c>0</c>, <c>1</c> or <c>X</c>).</param>
/// <param name="ControlCell">Index of the controlling cell for three-state or bidirectional cells.</param>
/// <param name="DisableValue">Value of the control cell that disables the output.</param>
public sealed record class BsdlCell(
    int Index,
    string CellType,
    string Port,
    BsdlCellFunction Function,
    char SafeValue,
    int? ControlCell = null,
    char? DisableValue = null);

/// <summary>A TAP instruction and its opcode.</summary>
/// <param name="Name">Instruction name, for example <c>EXTEST</c>.</param>
/// <param name="Opcode">Opcode bit string, for example <c>000000</c>.</param>
public sealed record class BsdlInstruction(string Name, string Opcode);

/// <summary>
/// Immutable parsed BSDL device description.
/// <satisfies id="JF-BSDL-001"/>
/// </summary>
/// <param name="Entity">VHDL entity name.</param>
/// <param name="BoundaryLength">Length of the boundary register.</param>
/// <param name="Instructions">TAP instructions.</param>
/// <param name="Cells">Boundary register cells.</param>
/// <param name="PinMap">Port to package pin mapping.</param>
public sealed record class BsdlModel(
    string Entity,
    int BoundaryLength,
    IReadOnlyList<BsdlInstruction> Instructions,
    IReadOnlyList<BsdlCell> Cells,
    IReadOnlyDictionary<string, string> PinMap);
