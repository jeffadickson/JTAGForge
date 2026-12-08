using JTAGForge.Bsdl;

namespace JTAGForge.Tap;

/// <summary>
/// One simulated IEEE 1149.1 device in a boundary-scan chain: instruction register, IDCODE, BYPASS and a live
/// boundary-scan register driven from a parsed <see cref="BsdlModel"/>.
/// <satisfies id="JF-SIM-001"/>
/// </summary>
public sealed class SimulatedBsdlTap
{
    private readonly List<string> history = [];
    private readonly ulong bypassOpcode;
    private readonly ulong idcodeOpcode;
    private readonly BsdlCellGraph? graph;
    private readonly Dictionary<string, bool> externalInputs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a simulated TAP. A tap without a <paramref name="model"/> supports only IDCODE (when set) and BYPASS.</summary>
    public SimulatedBsdlTap(string name, int irWidth, BsdlModel? model, uint? idCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(irWidth, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(irWidth, 64);
        Name = name;
        IrWidth = irWidth;
        Model = model;
        IdCode = idCode;
        graph = model is null ? null : new BsdlCellGraph(model);
        bypassOpcode = irWidth == 64 ? ulong.MaxValue : (1UL << irWidth) - 1;
        idcodeOpcode = model is not null && model.TryGetOpcode("IDCODE", out ulong op) ? op : 1UL;
        Latch = new byte[graph?.FrameBytes ?? 0];
        Reset();
    }

    /// <summary>Creates a simulated BYPASS-only device (no IDCODE, no boundary register).</summary>
    public static SimulatedBsdlTap Bypass(string name, int irWidth) => new(name, irWidth, null, null);

    /// <summary>Device label used in diagnostics.</summary>
    public string Name { get; }

    /// <summary>Instruction register width in bits.</summary>
    public int IrWidth { get; }

    /// <summary>BSDL model, or null for a BYPASS-only device.</summary>
    public BsdlModel? Model { get; }

    /// <summary>32-bit IDCODE, or null when the device has none.</summary>
    public uint? IdCode { get; }

    /// <summary>Current instruction register value.</summary>
    public ulong Instruction { get; private set; }

    /// <summary>Boundary-register update latch (what EXTEST drives onto pins).</summary>
    public byte[] Latch { get; }

    /// <summary>Snapshot of <see cref="Latch"/> taken the moment EXTEST was last loaded (proves PRELOAD happened first).</summary>
    public byte[]? LatchAtExtestEntry { get; private set; }

    /// <summary>Decoded instruction names in the order they were loaded, for example <c>PRELOAD</c> then <c>EXTEST</c>.</summary>
    public IReadOnlyList<string> ExecutedInstructions => history;

    /// <summary>Raised after Update-DR writes the boundary latch.</summary>
    public event Action<SimulatedBsdlTap>? BsrUpdated;

    /// <summary>Forces the level an input pin observes (used when no loopback drives it).</summary>
    public void SetExternalInput(string pinOrPort, bool level) => externalInputs[pinOrPort] = level;

    /// <summary>Whether an externally forced level exists for the port.</summary>
    internal bool TryGetExternalInput(string port, out bool level) => externalInputs.TryGetValue(port, out level);

    internal BsdlCellGraph? Graph => graph;

    /// <summary>Decodes the current instruction to its name(s), joined with <c>/</c> when opcodes are shared.</summary>
    public string CurrentInstructionName => Decode(Instruction);

    /// <summary>True when the current instruction is EXTEST.</summary>
    public bool IsExtest => Is(CurrentInstructionName, "EXTEST");

    internal void Reset()
    {
        Instruction = IdCode.HasValue ? idcodeOpcode : bypassOpcode;
        Array.Clear(Latch);
    }

    internal void LoadInstruction(ulong value)
    {
        Instruction = value;
        string name = Decode(value);
        history.Add(name);
        if (Is(name, "EXTEST"))
            LatchAtExtestEntry = (byte[])Latch.Clone();
    }

    internal string Decode(ulong ir)
    {
        if (ir == bypassOpcode)
            return "BYPASS";
        if (Model is null)
            return IdCode.HasValue && ir == idcodeOpcode ? "IDCODE" : $"0x{ir:X}";

        var names = new List<string>();
        foreach (BsdlInstruction i in Model.Instructions)
        {
            if (Model.TryGetOpcode(i.Name, out ulong op) && op == ir && !names.Contains(i.Name))
                names.Add(i.Name);
        }

        return names.Count == 0 ? $"0x{ir:X}" : string.Join('/', names);
    }

    internal static bool Is(string decoded, string instruction) =>
        decoded.Split('/').Contains(instruction, StringComparer.OrdinalIgnoreCase);

    /// <summary>Level this device drives onto <paramref name="pinOrPort"/> (true/false), or null when Hi-Z or not in EXTEST.</summary>
    public bool? DrivenLevel(string pinOrPort)
    {
        if (graph is null || !IsExtest || !graph.TryGetPin(pinOrPort, out PinCellBinding? pin) || pin.OutputCell is null)
            return null;
        if (pin.ControlCell is { } control && pin.DisableValue is char disable
            && BsdlCellGraph.GetBit(Latch, control.Index) == (disable == '1'))
            return null;
        return BsdlCellGraph.GetBit(Latch, pin.OutputCell.Index);
    }

    internal void CaptureIr(List<bool> reg)
    {
        // IEEE 1149.1: the two LSBs captured into the IR are always 01 (bit 0 = 1, bit 1 = 0).
        reg.Add(true);
        reg.Add(false);
        for (int i = 2; i < IrWidth; i++)
            reg.Add(false);
    }

    internal void CaptureDr(List<bool> reg, Func<SimulatedBsdlTap, string, bool> resolveInput)
    {
        string name = CurrentInstructionName;
        if (Is(name, "BYPASS") || Model is null && !(IdCode.HasValue && Is(name, "IDCODE")))
        {
            reg.Add(false);
            return;
        }

        if (Is(name, "IDCODE") && IdCode.HasValue)
        {
            for (int b = 0; b < 32; b++)
                reg.Add(((IdCode.Value >> b) & 1) != 0);
            return;
        }

        if (Model is not null && (Is(name, "EXTEST") || Is(name, "SAMPLE") || Is(name, "PRELOAD")))
        {
            foreach (BsdlCell cell in Model.Cells)
            {
                bool observesPin = cell.Function is BsdlCellFunction.Input or BsdlCellFunction.AcInput
                    or BsdlCellFunction.Clock or BsdlCellFunction.ObserveOnly or BsdlCellFunction.Bidir;
                reg.Add(observesPin ? resolveInput(this, cell.Port) : BsdlCellGraph.GetBit(Latch, cell.Index));
            }

            return;
        }

        reg.Add(false);
    }

    internal void UpdateDr(IReadOnlyList<bool> segment)
    {
        string name = CurrentInstructionName;
        if (Model is null || !(Is(name, "EXTEST") || Is(name, "PRELOAD")))
            return;
        for (int i = 0; i < Model.BoundaryLength && i < segment.Count; i++)
            BsdlCellGraph.SetBit(Latch, i, segment[i]);
        BsrUpdated?.Invoke(this);
    }

    /// <summary>Number of bits this device contributes to the data-register scan for its current instruction.</summary>
    internal int ActiveDrBits()
    {
        string name = CurrentInstructionName;
        if (Is(name, "BYPASS") || Model is null && !(IdCode.HasValue && Is(name, "IDCODE")))
            return 1;
        if (Is(name, "IDCODE") && IdCode.HasValue)
            return 32;
        if (Model is not null && (Is(name, "EXTEST") || Is(name, "SAMPLE") || Is(name, "PRELOAD")))
            return Model.BoundaryLength;
        return 1;
    }
}
