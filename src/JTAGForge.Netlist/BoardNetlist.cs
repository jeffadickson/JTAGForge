namespace JTAGForge.Netlist;

/// <summary>Electrical role of a net.</summary>
public enum NetKind
{
    /// <summary>Ordinary signal.</summary>
    Signal,

    /// <summary>Power rail.</summary>
    Power,

    /// <summary>Ground.</summary>
    Ground,

    /// <summary>Differential pair member.</summary>
    Differential,

    /// <summary>Unconnected or no-connect pin.</summary>
    NoConnect,
}

/// <summary>A component pin on a net.</summary>
/// <param name="RefDes">Reference designator, for example <c>U1</c>.</param>
/// <param name="Pin">Pin name or number, for example <c>L14</c>.</param>
public sealed record class NetPinRef(string RefDes, string Pin);

/// <summary>A placed component.</summary>
/// <param name="RefDes">Reference designator.</param>
/// <param name="Part">Part or value.</param>
/// <param name="Package">Footprint or package, if known.</param>
public sealed record class BoardComponent(string RefDes, string Part, string? Package = null);

/// <summary>A named net and the pins on it.</summary>
/// <param name="Name">Net name.</param>
/// <param name="Kind">Electrical role.</param>
/// <param name="Pins">Connected pins.</param>
public sealed record class BoardNet(string Name, NetKind Kind, IReadOnlyList<NetPinRef> Pins);

/// <summary>An immutable board connectivity description.</summary>
/// <param name="BoardName">Board name.</param>
/// <param name="Components">Components.</param>
/// <param name="Nets">Nets.</param>
public sealed record class BoardNetlist(
    string BoardName,
    IReadOnlyList<BoardComponent> Components,
    IReadOnlyList<BoardNet> Nets);
