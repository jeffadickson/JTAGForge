using RailwayForge;

namespace JTAGForge.Bsdl;

/// <summary>
/// Semantic validation of a <see cref="BsdlModel"/> using multi-error accumulation.
/// <satisfies id="JF-BSDL-002"/>
/// </summary>
public static class BsdlValidator
{
    private static readonly string[] MandatoryInstructions = ["BYPASS", "SAMPLE", "EXTEST"];

    /// <summary>Validates <paramref name="model"/>, returning it unchanged or every problem found.</summary>
    public static Result<BsdlModel, IReadOnlyList<JtagError>> Validate(BsdlModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var bag = new ValidationBag<JtagError>();

        bag.Check(!string.IsNullOrWhiteSpace(model.Entity),
            new JtagError.Validation("entity", "BSDL entity name is required."));
        bag.Check(model.BoundaryLength > 0,
            new JtagError.Validation("boundaryLength", "BOUNDARY_LENGTH must be positive."));

        foreach (string name in MandatoryInstructions)
        {
            bag.Check(
                model.Instructions.Any(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)),
                () => new JtagError.Validation("instructions", $"Mandatory instruction {name} is missing."));
        }

        if (model.InstructionLength > 0)
        {
            foreach (BsdlInstruction instruction in model.Instructions)
            {
                bag.Check(instruction.Opcode.Length == model.InstructionLength,
                    () => new JtagError.Validation("instructions",
                        $"Opcode for {instruction.Name} has {instruction.Opcode.Length} bits but INSTRUCTION_LENGTH is {model.InstructionLength}."));
                bag.Check(instruction.Opcode.All(c => c is '0' or '1' or 'X' or 'x'),
                    () => new JtagError.Validation("instructions", $"Opcode for {instruction.Name} contains characters other than 0, 1 or X."));
            }
        }

        var seen = new HashSet<int>();
        foreach (BsdlCell cell in model.Cells)
        {
            bag.Check(cell.Index >= 0 && cell.Index < model.BoundaryLength,
                () => new JtagError.Validation("cells", $"Cell index {cell.Index} is outside 0..{model.BoundaryLength - 1}."));
            bag.Check(seen.Add(cell.Index),
                () => new JtagError.Validation("cells", $"Duplicate cell index {cell.Index}."));
            if (cell.ControlCell is int control)
            {
                bag.Check(control >= 0 && control < model.BoundaryLength,
                    () => new JtagError.Validation("cells", $"Cell {cell.Index} references out-of-range control cell {control}."));
            }
        }

        return bag.Build(() => model);
    }
}
