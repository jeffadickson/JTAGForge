namespace JTAGForge.Atpg;

/// <summary>Interconnect ATPG vector generation algorithm.</summary>
public enum InterconnectAlgorithm
{
    /// <summary>Modified Counting Sequence (Kautz/Wagner): O(log N) vectors avoiding all-0 and all-1 codes.</summary>
    ModifiedCounting,

    /// <summary>Modified Counting plus bitwise complement: eliminates wired-AND/OR bridge aliasing.</summary>
    TrueComplement,

    /// <summary>Walking-1: drives exactly one net high per vector.</summary>
    WalkingOne,

    /// <summary>Walking-0: drives exactly one net low per vector.</summary>
    WalkingZero,
}

/// <summary>A resolved boundary-scan pin endpoint belonging to a board net.</summary>
/// <param name="TapIndex">Zero-based TAP index in the scan chain.</param>
/// <param name="RefDes">Component reference designator (e.g. <c>U1</c>).</param>
/// <param name="PortName">BSDL port name (e.g. <c>IO(0)</c>).</param>
/// <param name="PackagePin">Package pin from the BSDL pin map, if present.</param>
/// <param name="CanDrive">True when the pin has a driveable output cell approved by the safety fence.</param>
/// <param name="CanObserve">True when the pin has an observable input cell.</param>
public sealed record class ChainPinEndpoint(
    int TapIndex,
    string RefDes,
    string PortName,
    string? PackagePin,
    bool CanDrive,
    bool CanObserve);

/// <summary>A board signal net bound to one safe driver and one or more observable receivers.</summary>
/// <param name="NetName">Net name from the board netlist.</param>
/// <param name="Driver">Chosen safe driver endpoint (all other endpoints stay Hi-Z).</param>
/// <param name="Receivers">Observable receiver endpoints checked against the driven vector.</param>
public sealed record class TestableNet(
    string NetName,
    ChainPinEndpoint Driver,
    IReadOnlyList<ChainPinEndpoint> Receivers);

/// <summary>A board net excluded from interconnect ATPG with an actionable reason.</summary>
/// <param name="NetName">Net name.</param>
/// <param name="Reason">Why the net was not included in the test plan.</param>
public sealed record class SkippedNet(string NetName, string Reason);

/// <summary>One interconnect test vector and its pre-verified per-TAP BSR frames.</summary>
/// <param name="Index">Zero-based vector index.</param>
/// <param name="NetValues">Driven logic value for each testable net (parallel to <see cref="InterconnectTestPlan.Nets"/>).</param>
/// <param name="TapFrames">Fence-verified BSR drive frame per TAP index.</param>
public sealed record class InterconnectVector(
    int Index,
    bool[] NetValues,
    IReadOnlyDictionary<int, byte[]> TapFrames);

/// <summary>Compiled, deterministic interconnect ATPG plan ready for batched execution or SVF export.</summary>
/// <param name="Algorithm">Vector generation algorithm used.</param>
/// <param name="Nets">Testable nets in deterministic sorted order.</param>
/// <param name="SkippedNets">Board nets excluded from driving.</param>
/// <param name="Vectors">Ordered test vectors.</param>
public sealed record class InterconnectTestPlan(
    InterconnectAlgorithm Algorithm,
    IReadOnlyList<TestableNet> Nets,
    IReadOnlyList<SkippedNet> SkippedNets,
    IReadOnlyList<InterconnectVector> Vectors);

/// <summary>Classification of a diagnosed interconnect fault.</summary>
public enum InterconnectFaultKind
{
    /// <summary>Net or pin read constant low across all vectors (stuck-at-0 or unpulled open).</summary>
    StuckAt0,

    /// <summary>Net or pin read constant high across all vectors (stuck-at-1 or pulled-up open).</summary>
    StuckAt1,

    /// <summary>Specific receiver pin failed while another receiver on the same net passed (pin-exact open).</summary>
    OpenPin,

    /// <summary>Two nets exhibited wired-AND or wired-OR bridge coupling.</summary>
    BridgeShort,

    /// <summary>Observed bit pattern differed from expected without matching a simple stuck-at or 2-net bridge.</summary>
    Mismatch,
}

/// <summary>A pin-exact diagnosed interconnect fault.</summary>
/// <param name="Kind">Fault classification.</param>
/// <param name="NetName">Primary failing net name.</param>
/// <param name="SecondNetName">Coupled net name for <see cref="InterconnectFaultKind.BridgeShort"/>, otherwise null.</param>
/// <param name="RefDes">Failing receiver reference designator.</param>
/// <param name="Pin">Failing receiver port or pin name.</param>
/// <param name="ExpectedBits">Expected bit string across all vectors.</param>
/// <param name="ObservedBits">Observed bit string across all vectors.</param>
/// <param name="Summary">Human-readable diagnosis.</param>
public sealed record class DiagnosedInterconnectFault(
    InterconnectFaultKind Kind,
    string NetName,
    string? SecondNetName,
    string RefDes,
    string Pin,
    string ExpectedBits,
    string ObservedBits,
    string Summary);

/// <summary>Result of executing an interconnect ATPG plan.</summary>
/// <param name="Algorithm">Algorithm executed.</param>
/// <param name="VectorCount">Number of interconnect vectors applied.</param>
/// <param name="TestableNetCount">Number of JTAG-to-JTAG nets tested.</param>
/// <param name="SkippedNets">Board nets skipped for safety or topology reasons.</param>
/// <param name="Passed">True when zero faults were diagnosed.</param>
/// <param name="Faults">Diagnosed faults (empty when <paramref name="Passed"/> is true).</param>
/// <param name="BatchCount">Number of transport batches submitted during execution.</param>
public sealed record class InterconnectTestReport(
    InterconnectAlgorithm Algorithm,
    int VectorCount,
    int TestableNetCount,
    IReadOnlyList<SkippedNet> SkippedNets,
    bool Passed,
    IReadOnlyList<DiagnosedInterconnectFault> Faults,
    int BatchCount);
