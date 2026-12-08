using RailwayForge;

namespace JTAGForge.Bsdl;

/// <summary>Boundary cells bound to one device pin.</summary>
/// <param name="PortName">BSDL port name (for example <c>IO(3)</c>).</param>
/// <param name="PackagePin">Package pin from the pin map, if known.</param>
/// <param name="InputCell">Cell that observes the pin.</param>
/// <param name="OutputCell">Cell that drives the pin.</param>
/// <param name="ControlCell">Output-enable control cell.</param>
/// <param name="DisableValue">Control cell value that disables (tri-states) the output.</param>
public sealed record class PinCellBinding(
    string PortName,
    string? PackagePin,
    BsdlCell? InputCell,
    BsdlCell? OutputCell,
    BsdlCell? ControlCell,
    char? DisableValue);

/// <summary>
/// Pin-to-cell graph for one device with safe-frame construction, fence-checked drive and observation.
/// Frame bit <c>i</c> is boundary cell <c>i</c> (LSB-first within bytes; cell 0 is nearest TDO).
/// <satisfies id="JF-BSDL-001"/>
/// <satisfies id="JF-SAFE-001"/>
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public sealed class BsdlCellGraph
{
    private readonly Dictionary<string, PinCellBinding> lookup = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PinCellBinding> pins = [];

    /// <summary>Builds the graph for <paramref name="model"/>.</summary>
    public BsdlCellGraph(BsdlModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        Model = model;
        var byIndex = model.Cells.GroupBy(c => c.Index).ToDictionary(g => g.Key, g => g.First());

        foreach (IGrouping<string, BsdlCell> group in model.Cells.Where(c => c.Port != "*").GroupBy(c => c.Port, StringComparer.OrdinalIgnoreCase))
        {
            BsdlCell? input = group.FirstOrDefault(c => c.Function is BsdlCellFunction.Input or BsdlCellFunction.AcInput
                or BsdlCellFunction.Clock or BsdlCellFunction.ObserveOnly or BsdlCellFunction.Bidir);
            BsdlCell? output = group.FirstOrDefault(c => c.Function is BsdlCellFunction.Output2 or BsdlCellFunction.Output3
                or BsdlCellFunction.AcOutput or BsdlCellFunction.Bidir);
            BsdlCell? control = output?.ControlCell is int ci && byIndex.TryGetValue(ci, out BsdlCell? cc) ? cc : null;
            model.PinMap.TryGetValue(group.Key, out string? package);
            var binding = new PinCellBinding(group.Key, package, input, output, control, output?.DisableValue);
            pins.Add(binding);
            lookup[group.Key] = binding;
            if (package is not null)
                lookup.TryAdd(package, binding);
        }
    }

    /// <summary>The device model.</summary>
    public BsdlModel Model { get; }

    /// <summary>Number of bytes in a boundary-register frame.</summary>
    public int FrameBytes => (Model.BoundaryLength + 7) / 8;

    /// <summary>All pins that have boundary cells.</summary>
    public IReadOnlyList<PinCellBinding> Pins => pins;

    /// <summary>Finds a pin by port name or package pin (case-insensitive).</summary>
    public bool TryGetPin(string pinOrPort, out PinCellBinding binding)
    {
        if (pinOrPort is not null && lookup.TryGetValue(pinOrPort, out PinCellBinding? found))
        {
            binding = found;
            return true;
        }

        binding = null!;
        return false;
    }

    /// <summary>Reads bit <paramref name="index"/> of a frame.</summary>
    public static bool GetBit(ReadOnlySpan<byte> frame, int index) =>
        (index >> 3) < frame.Length && ((frame[index >> 3] >> (index & 7)) & 1) != 0;

    /// <summary>Writes bit <paramref name="index"/> of a frame.</summary>
    public static void SetBit(Span<byte> frame, int index, bool value)
    {
        if (value) frame[index >> 3] |= (byte)(1 << (index & 7));
        else frame[index >> 3] &= (byte)~(1 << (index & 7));
    }

    /// <summary>Builds a frame with every cell at its BSDL safe value and every output disabled (Hi-Z) where gated.</summary>
    public byte[] BuildSafeBsrFrame()
    {
        byte[] frame = new byte[FrameBytes];
        foreach (BsdlCell cell in Model.Cells)
            SetBit(frame, cell.Index, cell.SafeValue == '1');
        foreach (PinCellBinding pin in pins)
        {
            if (pin.ControlCell is { } control && pin.DisableValue is char disable)
                SetBit(frame, control.Index, disable == '1');
        }

        return frame;
    }

    /// <summary>Sets the output of a pin high or low and enables it, after the safety fence approves.</summary>
    public Result<Unit, JtagError> ApplyPinDrive(Span<byte> frame, string pinOrPort, bool high, PinSafetyPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (frame.Length < FrameBytes)
            return new JtagError.Validation("frame", $"Frame must be at least {FrameBytes} bytes.");
        if (!TryGetPin(pinOrPort, out PinCellBinding? pin))
            return new JtagError.Validation("pin", $"Unknown pin or port '{pinOrPort}'.");
        if (Fence(pin, pinOrPort, policy).TryGetError(out JtagError? fenceError))
            return fenceError;
        if (pin.OutputCell is null)
            return new JtagError.Validation("pin", $"Pin '{pinOrPort}' has no output cell and cannot be driven.");

        SetBit(frame, pin.OutputCell.Index, high);
        if (pin.ControlCell is { } control && pin.DisableValue is char disable)
            SetBit(frame, control.Index, disable != '1');
        return Unit.Value;
    }

    /// <summary>Disables (tri-states) the output of a pin.</summary>
    public Result<Unit, JtagError> ApplyPinHiZ(Span<byte> frame, string pinOrPort)
    {
        if (frame.Length < FrameBytes)
            return new JtagError.Validation("frame", $"Frame must be at least {FrameBytes} bytes.");
        if (!TryGetPin(pinOrPort, out PinCellBinding? pin))
            return new JtagError.Validation("pin", $"Unknown pin or port '{pinOrPort}'.");
        if (pin.ControlCell is not { } control || pin.DisableValue is not char disable)
            return new JtagError.Validation("pin", $"Pin '{pinOrPort}' has no output-enable control cell and cannot be tri-stated.");
        SetBit(frame, control.Index, disable == '1');
        return Unit.Value;
    }

    /// <summary>Checks that <paramref name="frame"/> never enables an output on a pin forbidden by <paramref name="policy"/>.</summary>
    public Result<Unit, JtagError> VerifyFrameSafety(ReadOnlySpan<byte> frame, PinSafetyPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (frame.Length < FrameBytes)
            return new JtagError.Validation("frame", $"Frame must be at least {FrameBytes} bytes.");

        foreach (PinCellBinding pin in pins)
        {
            if (pin.OutputCell is null || !IsForbidden(pin, policy))
                continue;

            if (pin.ControlCell is { } control && pin.DisableValue is char disable)
            {
                if (GetBit(frame, control.Index) != (disable == '1'))
                    return new JtagError.SafetyViolation(pin.PortName, $"Frame enables the output of forbidden pin '{pin.PortName}'.");
            }
            else
            {
                return new JtagError.SafetyViolation(pin.PortName,
                    $"Forbidden pin '{pin.PortName}' has an ungated output cell and can never be safely driven in EXTEST.");
            }
        }

        return Unit.Value;
    }

    /// <summary>Reads the logic level of a pin from a captured frame.</summary>
    public Result<bool, JtagError> ReadPin(ReadOnlySpan<byte> capturedFrame, string pinOrPort)
    {
        if (!TryGetPin(pinOrPort, out PinCellBinding? pin))
            return new JtagError.Validation("pin", $"Unknown pin or port '{pinOrPort}'.");
        BsdlCell? cell = pin.InputCell ?? pin.OutputCell;
        if (cell is null)
            return new JtagError.Validation("pin", $"Pin '{pinOrPort}' has no observable cell.");
        return GetBit(capturedFrame, cell.Index);
    }

    private static bool IsForbidden(PinCellBinding pin, PinSafetyPolicy policy) =>
        policy.CheckCanDrive(pin.PortName).IsError
        || (pin.PackagePin is not null && policy.CheckCanDrive(pin.PackagePin).IsError);

    private static Result<Unit, JtagError> Fence(PinCellBinding pin, string requested, PinSafetyPolicy policy)
    {
        if (policy.CheckCanDrive(requested).TryGetError(out JtagError? e1))
            return e1;
        if (policy.CheckCanDrive(pin.PortName).TryGetError(out JtagError? e2))
            return e2;
        if (pin.PackagePin is not null && policy.CheckCanDrive(pin.PackagePin).TryGetError(out JtagError? e3))
            return e3;
        return Unit.Value;
    }
}
