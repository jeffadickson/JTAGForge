using System.Reflection;
using JTAGForge.Bsdl;
using JTAGForge.Netlist;
using JTAGForge.Tap;
using RailwayForge;

namespace JTAGForge.Simulation;

/// <summary>
/// A 2-TAP virtual interconnect bench (<c>U1</c> and <c>U2</c> in one scan chain) wired with 8 point-to-point
/// JTAG-to-JTAG nets (<c>BUS_0..BUS_7</c>), 1 multi-fanout net (<c>FAN_NET</c>), 1 same-device loopback
/// (<c>LOOP_NET</c>), a forbidden power net (<c>VCC_3V3</c>), and an unconnected pin (<c>NC_U1_11</c>).
/// Supports pin-exact opens, net/pin stuck-at faults, and wired-AND bridge shorts.
/// Results are simulated evidence, never physical bench results.
/// <satisfies id="JF-SIM-001"/>
/// <satisfies id="JF-ATPG-001"/>
/// <satisfies id="JF-ATPG-002"/>
/// </summary>
public sealed class VirtualInterconnectBoard
{
    private const uint U1IdCode = 0x1000081Bu;
    private const uint U2IdCode = 0x2000081Bu;

    private readonly Dictionary<string, SimulatedBsdlTap> tapsByName;
    private readonly Dictionary<string, string> pinToNet = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string RefDes, string Port)>> netToPins = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> openPins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> stuckTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string NetA, string NetB)> bridges = [];

    private VirtualInterconnectBoard(
        BsdlModel model,
        BoardNetlist netlist,
        IReadOnlyList<BoardFault> faults,
        HashSet<string> openPins,
        Dictionary<string, bool> stuckTargets,
        List<(string, string)> bridges)
    {
        Model = model;
        Netlist = netlist;
        Faults = faults;
        this.openPins = openPins;
        this.stuckTargets = stuckTargets;
        this.bridges = bridges;

        var u1 = new SimulatedBsdlTap("U1", 8, model, U1IdCode);
        var u2 = new SimulatedBsdlTap("U2", 8, model, U2IdCode);
        tapsByName = new Dictionary<string, SimulatedBsdlTap>(StringComparer.OrdinalIgnoreCase)
        {
            ["U1"] = u1,
            ["U2"] = u2,
        };

        Transport = new BoundaryScanSimulatedTransport([u1, u2]);
        Chain =
        [
            new ChainTap("U1", 8, model, U1IdCode),
            new ChainTap("U2", 8, model, U2IdCode),
        ];

        foreach (BoardNet net in netlist.Nets)
        {
            var list = new List<(string, string)>();
            foreach (NetPinRef p in net.Pins)
            {
                string key = PinKey(p.RefDes, p.Pin);
                pinToNet[key] = net.Name;
                list.Add((p.RefDes, p.Pin));
            }

            netToPins[net.Name] = list;
        }

        Transport.ExternalInputResolver = (tap, port) => PadLevel(tap.Name, port);
    }

    /// <summary>Simulated 2-TAP JTAG transport.</summary>
    public BoundaryScanSimulatedTransport Transport { get; }

    /// <summary>Clean-room BSDL model shared by U1 and U2.</summary>
    public BsdlModel Model { get; }

    /// <summary>Declared 2-device scan chain (TDO-nearest first: U1, U2).</summary>
    public IReadOnlyList<ChainTap> Chain { get; }

    /// <summary>Board netlist describing all wired nets.</summary>
    public BoardNetlist Netlist { get; }

    /// <summary>Injected physical faults.</summary>
    public IReadOnlyList<BoardFault> Faults { get; }

    /// <summary>Default safety policy forbidding power-enable pins and power nets.</summary>
    public PinSafetyPolicy SafetyPolicy { get; } = new(["PWR_EN", "M1", "VCC_3V3"]);

    /// <summary>Per-TAP safety policies dictionary.</summary>
    public IReadOnlyDictionary<int, PinSafetyPolicy> PoliciesByTap => new Dictionary<int, PinSafetyPolicy>
    {
        [0] = SafetyPolicy,
        [1] = SafetyPolicy,
    };

    /// <summary>Loads the embedded clean-room interconnect bench BSDL.</summary>
    public static BsdlModel LoadInterconnectBenchModel()
    {
        Assembly asm = typeof(VirtualInterconnectBoard).Assembly;
        using Stream stream = asm.GetManifestResourceStream("fpga_interconnect_bench.bsd")
            ?? throw new InvalidOperationException("Embedded interconnect bench BSDL is missing.");
        using var reader = new StreamReader(stream);
        Result<BsdlModel, JtagError> parsed = BsdlParser.Parse(reader.ReadToEnd());
        return parsed.TryGetValue(out BsdlModel? model, out JtagError? error)
            ? model
            : throw new InvalidOperationException($"Embedded interconnect bench BSDL is invalid: {error.Message}");
    }

    /// <summary>Builds the canonical 2-TAP virtual interconnect netlist.</summary>
    public static BoardNetlist BuildDefaultNetlist()
    {
        var nets = new List<BoardNet>();
        for (int i = 0; i < 8; i++)
            nets.Add(new BoardNet($"BUS_{i}", NetKind.Signal, [new NetPinRef("U1", $"IO({i})"), new NetPinRef("U2", $"IO({i})")]));

        nets.Add(new BoardNet("FAN_NET", NetKind.Signal, [new NetPinRef("U1", "IO(8)"), new NetPinRef("U2", "IO(8)"), new NetPinRef("U2", "IO(9)")]));
        nets.Add(new BoardNet("LOOP_NET", NetKind.Signal, [new NetPinRef("U1", "IO(9)"), new NetPinRef("U1", "IO(10)")]));
        nets.Add(new BoardNet("VCC_3V3", NetKind.Power, [new NetPinRef("U1", "PWR_EN"), new NetPinRef("U2", "PWR_EN")]));
        nets.Add(new BoardNet("NC_U1_11", NetKind.NoConnect, [new NetPinRef("U1", "IO(11)")]));

        return new BoardNetlist(
            "interconnect-bench",
            [new BoardComponent("U1", "FPGA_INTERCONNECT_BENCH", "QFN48"), new BoardComponent("U2", "FPGA_INTERCONNECT_BENCH", "QFN48")],
            nets);
    }

    /// <summary>
    /// Creates a 2-TAP virtual interconnect board with optional faults.
    /// Fault targets may be <c>RefDes.Port</c> (e.g. <c>U2.IO(9)</c>) or a net name (e.g. <c>BUS_3</c>).
    /// </summary>
    public static Result<VirtualInterconnectBoard, JtagError> Create(IEnumerable<BoardFault>? faults = null)
    {
        BsdlModel model = LoadInterconnectBenchModel();
        var graph = new BsdlCellGraph(model);
        BoardNetlist netlist = BuildDefaultNetlist();
        var netNames = netlist.Nets.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pinLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (BoardNet net in netlist.Nets)
        {
            foreach (NetPinRef p in net.Pins)
                pinLookup[PinKey(p.RefDes, p.Pin)] = net.Name;
        }

        Result<(string Target, bool IsNet), JtagError> ResolveTarget(string spec)
        {
            if (netNames.Contains(spec))
                return (spec, true);

            int dot = spec.IndexOf('.');
            if (dot > 0 && dot < spec.Length - 1)
            {
                string rd = spec[..dot];
                string pin = spec[(dot + 1)..];
                if ((rd.Equals("U1", StringComparison.OrdinalIgnoreCase) || rd.Equals("U2", StringComparison.OrdinalIgnoreCase))
                    && graph.TryGetPin(pin, out PinCellBinding? binding))
                {
                    return (PinKey(rd.ToUpperInvariant(), binding.PortName), false);
                }
            }

            return new JtagError.Validation("fault", $"Unknown interconnect fault target '{spec}'. Use a net name (e.g. BUS_3) or RefDes.Pin (e.g. U2.IO(9)).");
        }

        var list = (faults ?? []).ToList();
        var openPins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stuckTargets = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var bridges = new List<(string, string)>();

        foreach (BoardFault fault in list)
        {
            switch (fault)
            {
                case BoardFault.Open o:
                    if (!ResolveTarget(o.Pin).TryGetValue(out var openRes, out JtagError? e1)) return e1;
                    if (openRes.IsNet)
                    {
                        foreach (NetPinRef p in netlist.Nets.First(n => n.Name.Equals(openRes.Target, StringComparison.OrdinalIgnoreCase)).Pins)
                            openPins.Add(PinKey(p.RefDes, p.Pin));
                    }
                    else
                    {
                        openPins.Add(openRes.Target);
                    }

                    break;

                case BoardFault.StuckAt s:
                    if (!ResolveTarget(s.Pin).TryGetValue(out var stuckRes, out JtagError? e2)) return e2;
                    stuckTargets[stuckRes.Target] = s.Level;
                    break;

                case BoardFault.BridgeShort b:
                    if (!ResolveTarget(b.PinA).TryGetValue(out var aRes, out JtagError? e3)) return e3;
                    if (!ResolveTarget(b.PinB).TryGetValue(out var bRes, out JtagError? e4)) return e4;
                    string netA = aRes.IsNet ? aRes.Target : pinLookup.GetValueOrDefault(aRes.Target, aRes.Target);
                    string netB = bRes.IsNet ? bRes.Target : pinLookup.GetValueOrDefault(bRes.Target, bRes.Target);
                    bridges.Add((netA, netB));
                    break;
            }
        }

        return new VirtualInterconnectBoard(model, netlist, list, openPins, stuckTargets, bridges);
    }

    private HashSet<string> ConnectedNets(string net)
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

    private bool PadLevel(string refDes, string port)
    {
        string key = PinKey(refDes, port);
        if (stuckTargets.TryGetValue(key, out bool pinStuck))
            return pinStuck;

        if (openPins.Contains(key))
            return tapsByName[refDes].DrivenLevel(port) ?? false;

        if (!pinToNet.TryGetValue(key, out string? netName))
            return tapsByName[refDes].DrivenLevel(port) ?? false;

        HashSet<string> group = ConnectedNets(netName);
        foreach (string n in group)
        {
            if (stuckTargets.TryGetValue(n, out bool netStuck))
                return netStuck;
        }

        bool anyHigh = false;
        foreach (string n in group)
        {
            if (!netToPins.TryGetValue(n, out List<(string RefDes, string Port)>? members))
                continue;
            foreach ((string rd, string pt) in members)
            {
                string memberKey = PinKey(rd, pt);
                if (openPins.Contains(memberKey))
                    continue;
                if (tapsByName[rd].DrivenLevel(pt) is bool driven)
                {
                    if (!driven)
                        return false; // wired-AND contention / low dominates
                    anyHigh = true;
                }
            }
        }

        return anyHigh;
    }

    private static string PinKey(string refDes, string port) => $"{refDes}.{port}";
}
