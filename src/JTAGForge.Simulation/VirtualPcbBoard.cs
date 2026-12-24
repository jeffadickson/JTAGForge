using System.Reflection;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.Devices;
using JTAGForge.Tap;
using RailwayForge;

namespace JTAGForge.Simulation;

/// <summary>
/// A virtual PCB: a simulated boundary-scan FPGA wired to a SPI NOR flash, a SPI NAND flash, a parallel 8-bit ONFI NAND
/// and an I2C device through a net router that can inject opens, stuck-at faults and bridge shorts. Boards pull up CS, MISO,
/// the NAND control lines, R/B# and the I2C lines, as real boards do. Results are simulated evidence, never bench results.
/// <satisfies id="JF-SIM-001"/>
/// </summary>
public sealed class VirtualPcbBoard
{
    private const uint FpgaIdCode = 0x0000081Bu;

    private static readonly string[] PullUpNets =
    [
        "CS_N", "NAND_CS_N", "MISO", "NAND_CE_N", "NAND_WE_N", "NAND_RE_N", "NAND_RB_N", "I2C_SCL", "I2C_SDA", "ADC_CS_N", "ADC_SCLK",
        "SRAM_CS_N", "FRAM_CS_N", "MEM_CE_N", "MEM_OE_N", "MEM_WE_N", // DAC_CS_N floats on purpose: only an explicit hold keeps the DAC deselected.
    ];

    /// <summary>Size of the virtual SPI SRAM.</summary>
    public const int SramBytes = 128 * 1024;

    /// <summary>Size of the virtual SPI FRAM.</summary>
    public const int FramBytes = 8 * 1024;

    private readonly SimulatedBsdlTap fpga;
    private readonly List<IVirtualChip> chips;
    private readonly VirtualSpiDac dac;
    private readonly HashSet<string> open = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> stuck = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string A, string B)> bridges = [];

    private VirtualPcbBoard(
        BsdlModel model,
        IReadOnlyList<BoardFault> faults,
        HashSet<string> open,
        Dictionary<string, bool> stuck,
        List<(string, string)> bridges,
        ushort adcSampleCode)
    {
        Model = model;
        Faults = faults;
        AdcSampleCode = (ushort)(adcSampleCode & 0x0FFF);
        this.open = open;
        this.stuck = stuck;
        this.bridges = bridges;

        fpga = new SimulatedBsdlTap("U1", 8, model, FpgaIdCode);
        Transport = new BoundaryScanSimulatedTransport([fpga]);
        Chain = [new ChainTap("U1", 8, model, FpgaIdCode)];

        NorPins = new SpiPinMap("CS_N", "SCK", "MOSI", "MISO");
        NandPins = new SpiPinMap("NAND_CS_N", "SCK", "MOSI", "MISO");
        OnfiPins = new Nand8PinMap("NAND_CE_N", "NAND_CLE", "NAND_ALE", "NAND_WE_N", "NAND_RE_N", "NAND_RB_N",
            [.. Enumerable.Range(0, 8).Select(i => $"NAND_IO({i})")]);
        I2cPins = new I2cPinMap("I2C_SCL", "I2C_SDA");
        AdcPins = new SpiPinMap("ADC_CS_N", "ADC_SCLK", null, "ADC_SDATA", SpiMode.Mode3);

        SramPins = new SpiPinMap("SRAM_CS_N", "SCK", "MOSI", "MISO");
        FramPins = new SpiPinMap("FRAM_CS_N", "SCK", "MOSI", "MISO");
        ParallelPins = new ParallelPinMap("MEM_CE_N", "MEM_OE_N", "MEM_WE_N", [.. Enumerable.Range(0, 8).Select(i => $"MEM_A({i})")], OnfiPins.Io);
        dac = new VirtualSpiDac(DacSelect, "SCK");

        chips =
        [
            new VirtualSpiNorChip(NorPins.ChipSelectN, NorPins.Clock, NorPins.Mosi!, NorPins.Miso),
            new VirtualSpiNandChip(NandPins.ChipSelectN, NandPins.Clock, NandPins.Mosi!, NandPins.Miso),
            new VirtualOnfiNand8Chip(OnfiPins.CeN, OnfiPins.Cle, OnfiPins.Ale, OnfiPins.WeN, OnfiPins.ReN, OnfiPins.RbN, OnfiPins.Io),
            new VirtualI2cDevice(I2cPins.Scl, I2cPins.Sda, 0x50),
            new VirtualAdc12S101Chip(AdcPins.ChipSelectN, AdcPins.Clock, AdcPins.Miso, AdcSampleCode),
            new VirtualSpiSramChip(SramPins.ChipSelectN, SramPins.Clock, SramPins.Mosi!, SramPins.Miso, SramBytes),
            new VirtualSpiFramChip(FramPins.ChipSelectN, FramPins.Clock, FramPins.Mosi!, FramPins.Miso, FramBytes),
            new VirtualParallelMemoryChip(ParallelPins),
            dac,
        ];

        Transport.ConnectLoopback(fpga, "LOOP_A", fpga, "LOOP_B");
        Transport.ExternalInputResolver = (_, port) => PadLevel(port);
        fpga.BsrUpdated += _ => Evaluate();
    }

    /// <summary>Simulated transport carrying the FPGA's JTAG chain.</summary>
    public BoundaryScanSimulatedTransport Transport { get; }

    /// <summary>The FPGA's BSDL model.</summary>
    public BsdlModel Model { get; }

    /// <summary>Declared scan chain (one device).</summary>
    public IReadOnlyList<ChainTap> Chain { get; }

    /// <summary>Index of the FPGA in <see cref="Chain"/>.</summary>
    public int TapIndex => 0;

    /// <summary>Faults injected into this board.</summary>
    public IReadOnlyList<BoardFault> Faults { get; }

    /// <summary>Pins of the SPI NOR flash.</summary>
    public SpiPinMap NorPins { get; }

    /// <summary>Pins of the SPI NAND flash (shares SCK, MOSI and MISO with the NOR).</summary>
    public SpiPinMap NandPins { get; }

    /// <summary>Pins of the ONFI NAND.</summary>
    public Nand8PinMap OnfiPins { get; }

    /// <summary>Pins of the I2C bus.</summary>
    public I2cPinMap I2cPins { get; }

    /// <summary>3-wire SPI Mode 3 pins of the virtual TI ADC12S101.</summary>
    public SpiPinMap AdcPins { get; }

    /// <summary>Pins of the SPI SRAM (shares SCK, MOSI and MISO with the NOR).</summary>
    public SpiPinMap SramPins { get; }

    /// <summary>Pins of the SPI FRAM (shares SCK, MOSI and MISO with the NOR).</summary>
    public SpiPinMap FramPins { get; }

    /// <summary>Pins of the 256-byte parallel memory (shares its data pins with the ONFI NAND).</summary>
    public ParallelPinMap ParallelPins { get; }

    /// <summary>Chip select of the write-only SPI DAC on the shared bus.</summary>
    public string DacSelect => "DAC_CS_N";

    /// <summary>Clock edges the DAC took while selected. Any value above zero means its output could have changed.</summary>
    public int DacClocksWhileSelected => dac.ClocksWhileSelected;

    /// <summary>12-bit sample code served by the virtual ADC12S101 (default <c>0x0A5C</c> = 2652).</summary>
    public ushort AdcSampleCode { get; }

    /// <summary>Fence that forbids the power-enable pin.</summary>
    public PinSafetyPolicy SafetyPolicy { get; } = new(["PWR_EN", "M1"]);

    /// <summary>Expectation matching the virtual NOR flash.</summary>
    public SpiNorExpectation NorExpectation { get; } = new(0xEF, 0x40, 0x16, RequireSfdp: true, ExpectIdleMisoHigh: true);

    /// <summary>Expectation matching the virtual SPI NAND.</summary>
    public SpiNandExpectation NandExpectation { get; } = new(0xEF, 0xAA);

    /// <summary>Expectation matching the virtual ONFI NAND.</summary>
    public OnfiNandExpectation OnfiExpectation { get; } = new(0x2C, 0xF1, RequireParameterPageCrc: true, RequireBusyPulse: true);

    /// <summary>I2C addresses that must acknowledge.</summary>
    public IReadOnlyList<byte> ExpectedI2cAddresses { get; } = [0x50];

    /// <summary>Loads the embedded copper bench BSDL (hand-written, not a vendor file).</summary>
    public static BsdlModel LoadCopperBenchModel()
    {
        Assembly asm = typeof(VirtualPcbBoard).Assembly;
        using Stream stream = asm.GetManifestResourceStream("fpga_copper_bench.bsd")
            ?? throw new InvalidOperationException("Embedded copper bench BSDL is missing.");
        using var reader = new StreamReader(stream);
        Result<BsdlModel, JtagError> parsed = BsdlParser.Parse(reader.ReadToEnd());
        return parsed.TryGetValue(out BsdlModel? model, out JtagError? error)
            ? model
            : throw new InvalidOperationException($"Embedded copper bench BSDL is invalid: {error.Message}");
    }

    /// <summary>Creates a board, optionally with injected faults and a custom 12-bit ADC12S101 sample code.</summary>
    public static Result<VirtualPcbBoard, JtagError> CreateCopperBench(
        IEnumerable<BoardFault>? faults = null, ushort adcSampleCode = 0x0A5C)
    {
        BsdlModel model = LoadCopperBenchModel();
        var graph = new BsdlCellGraph(model);
        var list = (faults ?? []).ToList();
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stuck = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var bridges = new List<(string, string)>();

        Result<string, JtagError> Resolve(string pin) =>
            graph.TryGetPin(pin, out PinCellBinding? binding)
                ? binding.PortName
                : new JtagError.Validation("fault", $"Unknown pin '{pin}' in fault spec.");

        foreach (BoardFault fault in list)
        {
            switch (fault)
            {
                case BoardFault.Open o:
                    if (!Resolve(o.Pin).TryGetValue(out string? openNet, out JtagError? e1)) return e1;
                    open.Add(openNet);
                    break;
                case BoardFault.StuckAt s:
                    if (!Resolve(s.Pin).TryGetValue(out string? stuckNet, out JtagError? e2)) return e2;
                    stuck[stuckNet] = s.Level;
                    break;
                case BoardFault.BridgeShort b:
                    if (!Resolve(b.PinA).TryGetValue(out string? a, out JtagError? e3)) return e3;
                    if (!Resolve(b.PinB).TryGetValue(out string? c, out JtagError? e4)) return e4;
                    bridges.Add((a, c));
                    break;
            }
        }

        return new VirtualPcbBoard(model, list, open, stuck, bridges, adcSampleCode);
    }

    private void Evaluate()
    {
        foreach (IVirtualChip chip in chips)
            chip.Evaluate(net => NetLevel(net, includeChips: false));
    }

    private HashSet<string> Group(string net)
    {
        var group = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { net };
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach ((string a, string b) in bridges)
            {
                if (group.Contains(a) && group.Add(b)) grew = true;
                if (group.Contains(b) && group.Add(a)) grew = true;
            }
        }

        return group;
    }

    /// <summary>Level of a net as seen by chips (without chip drivers) or by everything (with them).</summary>
    private bool NetLevel(string net, bool includeChips)
    {
        HashSet<string> group = Group(net);
        foreach (string n in group)
        {
            if (stuck.TryGetValue(n, out bool level))
                return level;
        }

        bool any = false;
        foreach (string n in group)
        {
            if (!open.Contains(n) && fpga.DrivenLevel(n) is bool d)
            {
                if (!d) return false;
                any = true;
            }

            if (includeChips)
            {
                foreach (IVirtualChip chip in chips)
                {
                    if (chip.Drive(n) is bool c)
                    {
                        if (!c) return false;
                        any = true;
                    }
                }
            }
        }

        return any || group.Any(n => PullUpNets.Contains(n, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>What the FPGA input cell sees on a pad: the net, or only its own drive when the pin is open.</summary>
    private bool PadLevel(string port)
    {
        if (open.Contains(port))
            return fpga.DrivenLevel(port) ?? false;
        return NetLevel(port, includeChips: true);
    }
}
