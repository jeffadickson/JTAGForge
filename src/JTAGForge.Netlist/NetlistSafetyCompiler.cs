using System.Text.Json.Serialization;
using RailwayForge;

namespace JTAGForge.Netlist;

/// <summary>Result of compiling a netlist into a pin safety fence.</summary>
/// <param name="Policy">The derived fence (not serialized).</param>
/// <param name="TargetRefDes">Device whose pins were analysed.</param>
/// <param name="LockedPins">Pins of the target that are tied to power, ground or no-connect nets.</param>
/// <param name="LockedNets">Net names that were locked.</param>
/// <param name="Forbidden">Every pin or net name the fence forbids.</param>
/// <param name="NetCount">Number of nets in the netlist.</param>
public sealed record class NetlistSafetyReport(
    [property: JsonIgnore] PinSafetyPolicy Policy,
    string TargetRefDes,
    IReadOnlyList<string> LockedPins,
    IReadOnlyList<string> LockedNets,
    IReadOnlyList<string> Forbidden,
    int NetCount);

/// <summary>
/// Derives a <see cref="PinSafetyPolicy"/> from board connectivity: every pin of the target device that sits on a
/// power, ground or no-connect net can never be driven.
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public static class NetlistSafetyCompiler
{
    /// <summary>Compiles the fence for <paramref name="targetRefDes"/>.</summary>
    public static Result<NetlistSafetyReport, JtagError> CompilePolicy(
        BoardNetlist netlist, string targetRefDes, IEnumerable<string>? extraForbidden = null)
    {
        ArgumentNullException.ThrowIfNull(netlist);
        if (string.IsNullOrWhiteSpace(targetRefDes))
            return new JtagError.Validation("refdes", "A target reference designator is required.");
        if (!netlist.Nets.Any(n => n.Pins.Any(p => p.RefDes.Equals(targetRefDes, StringComparison.OrdinalIgnoreCase))))
            return new JtagError.Validation("refdes", $"Device '{targetRefDes}' does not appear on any net.");

        var pins = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var nets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (BoardNet net in netlist.Nets)
        {
            if (net.Kind is not (NetKind.Power or NetKind.Ground or NetKind.NoConnect))
                continue;
            foreach (NetPinRef pin in net.Pins.Where(p => p.RefDes.Equals(targetRefDes, StringComparison.OrdinalIgnoreCase)))
            {
                pins.Add(pin.Pin);
                nets.Add(net.Name);
            }
        }

        var forbidden = new SortedSet<string>(pins.Concat(nets), StringComparer.OrdinalIgnoreCase);
        foreach (string extra in extraForbidden ?? [])
        {
            if (!string.IsNullOrWhiteSpace(extra))
                forbidden.Add(extra);
        }

        return new NetlistSafetyReport(
            new PinSafetyPolicy(forbidden), targetRefDes, [.. pins], [.. nets], [.. forbidden], netlist.Nets.Count);
    }
}
