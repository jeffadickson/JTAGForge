namespace JTAGForge.Atpg;

/// <summary>SVF scan directive kind.</summary>
public enum SvfScanKind
{
    /// <summary>Scan Instruction Register (<c>SIR</c>).</summary>
    Sir,

    /// <summary>Scan Data Register (<c>SDR</c>).</summary>
    Sdr,

    /// <summary>Header Instruction Register (<c>HIR</c>).</summary>
    Hir,

    /// <summary>Header Data Register (<c>HDR</c>).</summary>
    Hdr,

    /// <summary>Trailer Instruction Register (<c>TIR</c>).</summary>
    Tir,

    /// <summary>Trailer Data Register (<c>TDR</c>).</summary>
    Tdr,
}

/// <summary>Closed hierarchy of parsed or generated SVF statements.</summary>
public closed record class SvfCommand
{
    /// <summary><c>FREQUENCY &lt;hz&gt; HZ;</c></summary>
    public sealed record class Frequency(double Hz) : SvfCommand;

    /// <summary><c>TRST ON|OFF|Z|ABSENT;</c></summary>
    public sealed record class Trst(string Mode) : SvfCommand;

    /// <summary><c>STATE &lt;path...&gt;;</c></summary>
    public sealed record class State(string Path) : SvfCommand;

    /// <summary><c>ENDIR &lt;state&gt;;</c></summary>
    public sealed record class EndIr(string EndState) : SvfCommand;

    /// <summary><c>ENDDR &lt;state&gt;;</c></summary>
    public sealed record class EndDr(string EndState) : SvfCommand;

    /// <summary><c>RUNTEST ...;</c></summary>
    public sealed record class RunTest(
        string? RunState,
        int? RunCount,
        string? RunClk,
        double? MinTimeSeconds,
        string? EndState) : SvfCommand;

    /// <summary>Scan command (<c>SIR</c>, <c>SDR</c>, <c>HIR</c>, <c>HDR</c>, <c>TIR</c>, <c>TDR</c>) with LSB-first bit arrays.</summary>
    public sealed record class Scan(
        SvfScanKind Kind,
        int BitLength,
        byte[]? Tdi,
        byte[]? Tdo,
        byte[]? Mask,
        byte[]? Smask) : SvfCommand;
}

/// <summary>An immutable Serial Vector Format (SVF) document.</summary>
/// <param name="Commands">Ordered SVF statements.</param>
public sealed record class SvfDocument(IReadOnlyList<SvfCommand> Commands);

/// <summary>Summary returned by <c>svf.parse</c>.</summary>
/// <param name="CommandCount">Total SVF statements parsed.</param>
/// <param name="SirCount">Number of <c>SIR</c> statements.</param>
/// <param name="SdrCount">Number of <c>SDR</c> statements.</param>
/// <param name="FrequencyHz">Declared TCK frequency in Hz, if any.</param>
/// <param name="TotalScanBits">Sum of bit lengths across all scan commands.</param>
public sealed record class SvfSummary(
    int CommandCount,
    int SirCount,
    int SdrCount,
    double? FrequencyHz,
    int TotalScanBits);
