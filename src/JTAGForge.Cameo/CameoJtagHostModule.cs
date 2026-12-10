using Cameo.Runtime.Interop;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.Netlist;
using JTAGForge.Tap;
using RailwayForge;

namespace JTAGForge.CameoJtag;

/// <summary>
/// The <c>jtag</c> host module exposed to Cameo-JTAG scripts: safety fence queries, physical-unit timing configuration,
/// netlist safety checks, chain discovery, pin sampling, virtual buses (SPI, ONFI NAND, I2C), and structured assertions.
/// <satisfies id="JF-LANG-001"/>
/// <satisfies id="JF-SAFE-002"/>
/// </summary>
public sealed class JtagHostModule
{
    private readonly HashSet<string> forbidden;
    private readonly JtagCapabilities granted;
    private readonly JtagChainSession? session;
    private readonly IReadOnlyList<ChainTap> chain;
    private readonly IReadOnlyList<BsdlModel> catalog;
    private readonly BsrWaveformRecorder? recorder;
    private readonly bool isSimulated;
    private readonly IReadOnlyDictionary<string, string> pinAliases;
    private readonly CancellationToken ct;
    private readonly List<CameoTestAssertion> assertions = [];
    private CameoBoardConfig boardConfig;

    /// <summary>Creates a read-only preflight host module bound to <paramref name="policy"/>.</summary>
    public JtagHostModule(PinSafetyPolicy policy)
        : this(policy, JtagCapabilities.ReadOnly, null, null, null, null, "preflight", true, null, CancellationToken.None)
    {
    }

    internal JtagHostModule(
        PinSafetyPolicy initialPolicy,
        JtagCapabilities granted,
        JtagChainSession? session,
        IReadOnlyList<ChainTap>? chain,
        IReadOnlyList<BsdlModel>? catalog,
        BsrWaveformRecorder? recorder,
        string boardName,
        bool isSimulated,
        IReadOnlyDictionary<string, string>? pinAliases,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(initialPolicy);
        forbidden = new HashSet<string>(initialPolicy.Forbidden, StringComparer.OrdinalIgnoreCase);
        this.granted = granted;
        this.session = session;
        this.chain = chain ?? [];
        this.catalog = catalog ?? [];
        this.recorder = recorder;
        this.isSimulated = isSimulated;
        this.pinAliases = pinAliases is not null
            ? new Dictionary<string, string>(pinAliases, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        this.ct = ct;
        boardConfig = new CameoBoardConfig(boardName, 1_000_000.0, 3.3, 1000.0);
    }

    /// <summary>Assertions recorded by <c>jtag.assert_*</c> calls during execution.</summary>
    public IReadOnlyList<CameoTestAssertion> Assertions => assertions;

    /// <summary>Most recent timing and voltage profile configured by the script.</summary>
    public CameoBoardConfig CurrentConfig => boardConfig;

    /// <summary>Total sleep duration requested by the script via <c>jtag.sleep</c> in milliseconds.</summary>
    public double TotalSleepMs { get; private set; }

    /// <summary>JTAGForge version string.</summary>
    [Expose("version")]
    public string Version() => "0.1.0";

    /// <summary>Whether the active safety fence allows driving <paramref name="pin"/>.</summary>
    [Expose("is_pin_allowed")]
    public bool IsPinAllowed(string pin) => EffectivePolicy().CheckCanDrive(pin).IsOk;

    /// <summary>Monotonically narrows the active safety fence by forbidding <paramref name="pin"/> (never widens).</summary>
    [Expose("forbid_pin")]
    public void ForbidPin(string pin)
    {
        if (!string.IsNullOrWhiteSpace(pin))
            forbidden.Add(pin.Trim());
    }

    /// <summary>Resolves a board pin alias (e.g. <c>led0</c> -> <c>L16</c>), returning <paramref name="name"/> unchanged when not aliased.</summary>
    [Expose("pin_alias")]
    public string PinAlias(string name) =>
        !string.IsNullOrWhiteSpace(name) && pinAliases.TryGetValue(name.Trim(), out string? resolved) ? resolved : name;

    /// <summary>
    /// Waits for <paramref name="delayMs"/> (compile-time dimension-checked <c>SharpUnits</c>, e.g. <c>jtag.sleep(150ms)</c>).
    /// Runs as a fast deterministic no-op on simulated probes and a real delay on hardware probes.
    /// </summary>
    [Expose("sleep")]
    public CameoResult<bool, CameoJtagError> Sleep([Unit("ms")] double delayMs)
    {
        if (double.IsNaN(delayMs) || delayMs < 0 || delayMs > 10_000.0)
            return CameoResult<bool, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"Sleep duration must be in [0, 10000 ms], got {delayMs} ms."));

        TotalSleepMs += delayMs;
        if (!isSimulated && delayMs > 0)
            Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).GetAwaiter().GetResult();
        return CameoResult<bool, CameoJtagError>.Ok(true);
    }

    /// <summary>
    /// Validates and records physical timing and voltage settings using compile-time dimension-checked <c>SharpUnits</c>
    /// parameters (e.g. <c>jtag.configure_timing(10MHz, 3.3V, 250ms)</c>).
    /// </summary>
    [Expose("configure_timing")]
    public CameoResult<CameoBoardConfig, CameoJtagError> ConfigureTiming(
        [Unit("Hz")] double tckHz,
        [Unit("V")] double ioVoltageV,
        [Unit("ms")] double timeoutMs)
    {
        if (double.IsNaN(tckHz) || tckHz <= 0 || tckHz > 100_000_000.0)
            return CameoResult<CameoBoardConfig, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"TCK frequency must be in (0, 100 MHz], got {tckHz} Hz."));
        if (double.IsNaN(ioVoltageV) || ioVoltageV < 0.8 || ioVoltageV > 5.5)
            return CameoResult<CameoBoardConfig, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"I/O voltage must be in [0.8 V, 5.5 V], got {ioVoltageV} V."));
        if (double.IsNaN(timeoutMs) || timeoutMs <= 0 || timeoutMs > 60_000.0)
            return CameoResult<CameoBoardConfig, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"Timeout must be in (0, 60000 ms], got {timeoutMs} ms."));

        boardConfig = boardConfig with { TckHz = tckHz, IoVoltageV = ioVoltageV, TimeoutMs = timeoutMs };
        return CameoResult<CameoBoardConfig, CameoJtagError>.Ok(boardConfig);
    }

    /// <summary>Parses a board netlist (<c>pcbforge</c>, <c>ipc356</c>, or <c>kicad</c>), compiles the safety fence for <paramref name="refDes"/>, and merges locked pins into the active fence.</summary>
    [Expose("check_netlist_safety")]
    public CameoResult<CameoNetlistSafetySummary, CameoJtagError> CheckNetlistSafety(string format, string source, string refDes)
    {
        Result<NetlistSafetyReport, JtagError> compiled = NetlistImporters.Parse(format, source)
            .Bind(netlist => NetlistSafetyCompiler.CompilePolicy(netlist, refDes));
        if (!compiled.TryGetValue(out NetlistSafetyReport? report, out JtagError? err))
            return CameoResult<CameoNetlistSafetySummary, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));

        foreach (string item in report.Forbidden)
            forbidden.Add(item);

        return CameoResult<CameoNetlistSafetySummary, CameoJtagError>.Ok(new CameoNetlistSafetySummary(
            report.TargetRefDes,
            [.. report.LockedPins],
            [.. report.LockedNets],
            [.. report.Forbidden],
            report.NetCount));
    }

    /// <summary>Resets the scan chain and discovers devices by IDCODE/BYPASS (read-only).</summary>
    [Expose("scan_chain")]
    public CameoResult<CameoDiscoveredTap[], CameoJtagError> ScanChain()
    {
        if (session is null)
            return CameoResult<CameoDiscoveredTap[], CameoJtagError>.Err(new CameoJtagError("VALIDATION", "No JTAG transport is attached in pure preflight mode."));

        Result<IReadOnlyList<DiscoveredDevice>, JtagError> res = session.DiscoverAsync(catalog, ct).AsTask().GetAwaiter().GetResult();
        if (!res.TryGetValue(out IReadOnlyList<DiscoveredDevice>? devices, out JtagError? err))
            return CameoResult<CameoDiscoveredTap[], CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));

        CameoDiscoveredTap[] taps = devices.Select(d => new CameoDiscoveredTap(
            d.Index,
            d.IdCode ?? 0u,
            d.IdCode is uint id ? $"0x{id:X8}" : "BYPASS",
            d.InstructionLength ?? 0,
            d.MatchedEntity ?? "")).ToArray();
        return CameoResult<CameoDiscoveredTap[], CameoJtagError>.Ok(taps);
    }

    /// <summary>Samples one device's boundary register without driving any pin (read-only).</summary>
    [Expose("sample_pins")]
    public CameoResult<Dictionary<string, bool>, CameoJtagError> SamplePins(int tapIndex = 0)
    {
        if (session is null || chain.Count == 0)
            return CameoResult<Dictionary<string, bool>, CameoJtagError>.Err(new CameoJtagError("VALIDATION", "No JTAG scan chain is attached in pure preflight mode."));

        Result<BsrSnapshot, JtagError> res = session.SampleAsync(chain, tapIndex, ct).AsTask().GetAwaiter().GetResult();
        if (!res.TryGetValue(out BsrSnapshot? snap, out JtagError? err))
            return CameoResult<Dictionary<string, bool>, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));

        return CameoResult<Dictionary<string, bool>, CameoJtagError>.Ok(new Dictionary<string, bool>(snap.ReadAllPins()));
    }

    /// <summary>
    /// Opens a fence-checked boundary-scan SPI master on the specified pins (requires <see cref="JtagCapabilities.ExtestDrive"/>).
    /// Pass an empty string for <paramref name="mosi"/> for 3-wire receive-only SPI chips (e.g. ADC12S101).
    /// <paramref name="mode"/> selects SPI Mode 0..3 (default 0).
    /// </summary>
    [Expose("spi")]
    public CameoResult<CameoSpiBus, CameoJtagError> Spi(string csN, string sck, string mosi, string miso, int tapIndex = 0, int mode = 0)
    {
        if (!HasExtest(out CameoJtagError? denied))
            return CameoResult<CameoSpiBus, CameoJtagError>.Err(denied!);
        if (session is null || chain.Count == 0)
            return CameoResult<CameoSpiBus, CameoJtagError>.Err(new CameoJtagError("VALIDATION", "No JTAG scan chain is attached."));
        if (mode is < 0 or > 3)
            return CameoResult<CameoSpiBus, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"SPI mode must be 0..3, got {mode}."));

        PinSafetyPolicy policy = EffectivePolicy();
        string? normalizedMosi = string.IsNullOrWhiteSpace(mosi) ? null : mosi;
        string[] drivePins = normalizedMosi is null ? [csN, sck] : [csN, sck, normalizedMosi];
        foreach (string drivePin in drivePins)
        {
            if (policy.CheckCanDrive(drivePin).TryGetError(out JtagError? fenceErr))
                return CameoResult<CameoSpiBus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(fenceErr));
        }

        var pinMap = new SpiPinMap(csN, sck, normalizedMosi, miso, (SpiMode)mode);
        Result<BsdlSpiBus, JtagError> created = BsdlSpiBus.Create(session, chain, tapIndex, pinMap, policy, recorder);
        return created.TryGetValue(out BsdlSpiBus? bus, out JtagError? err)
            ? CameoResult<CameoSpiBus, CameoJtagError>.Ok(new CameoSpiBus(bus, granted, ct))
            : CameoResult<CameoSpiBus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Opens a fence-checked 8-bit parallel ONFI NAND bus on the specified pins (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    [Expose("nand8")]
    public CameoResult<CameoNand8Bus, CameoJtagError> Nand8(
        string ceN, string cle, string ale, string weN, string reN, string rbN, string[] ioPins, int tapIndex = 0)
    {
        if (!HasExtest(out CameoJtagError? denied))
            return CameoResult<CameoNand8Bus, CameoJtagError>.Err(denied!);
        if (session is null || chain.Count == 0)
            return CameoResult<CameoNand8Bus, CameoJtagError>.Err(new CameoJtagError("VALIDATION", "No JTAG scan chain is attached."));

        PinSafetyPolicy policy = EffectivePolicy();
        foreach (string drivePin in new[] { ceN, cle, ale, weN, reN }.Concat(ioPins ?? []))
        {
            if (policy.CheckCanDrive(drivePin).TryGetError(out JtagError? fenceErr))
                return CameoResult<CameoNand8Bus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(fenceErr));
        }

        Result<BsdlNand8Bus, JtagError> created = BsdlNand8Bus.Create(
            session, chain, tapIndex, new Nand8PinMap(ceN, cle, ale, weN, reN, rbN, ioPins ?? []), policy);
        return created.TryGetValue(out BsdlNand8Bus? bus, out JtagError? err)
            ? CameoResult<CameoNand8Bus, CameoJtagError>.Ok(new CameoNand8Bus(bus, ct))
            : CameoResult<CameoNand8Bus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Opens a fence-checked open-drain I2C master on <paramref name="scl"/> and <paramref name="sda"/> (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    [Expose("i2c")]
    public CameoResult<CameoI2cBus, CameoJtagError> I2c(string scl, string sda, int tapIndex = 0)
    {
        if (!HasExtest(out CameoJtagError? denied))
            return CameoResult<CameoI2cBus, CameoJtagError>.Err(denied!);
        if (session is null || chain.Count == 0)
            return CameoResult<CameoI2cBus, CameoJtagError>.Err(new CameoJtagError("VALIDATION", "No JTAG scan chain is attached."));

        PinSafetyPolicy policy = EffectivePolicy();
        foreach (string drivePin in new[] { scl, sda })
        {
            if (policy.CheckCanDrive(drivePin).TryGetError(out JtagError? fenceErr))
                return CameoResult<CameoI2cBus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(fenceErr));
        }

        Result<BsdlI2cBus, JtagError> created = BsdlI2cBus.Create(session, chain, tapIndex, new I2cPinMap(scl, sda), policy);
        return created.TryGetValue(out BsdlI2cBus? bus, out JtagError? err)
            ? CameoResult<CameoI2cBus, CameoJtagError>.Ok(new CameoI2cBus(bus, ct))
            : CameoResult<CameoI2cBus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Opens a fence-checked boundary-scan GPIO bus on <paramref name="tapIndex"/> (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    [Expose("gpio")]
    public CameoResult<CameoGpioBus, CameoJtagError> Gpio(int tapIndex = 0)
    {
        if (!HasExtest(out CameoJtagError? denied))
            return CameoResult<CameoGpioBus, CameoJtagError>.Err(denied!);
        if (session is null || chain.Count == 0)
            return CameoResult<CameoGpioBus, CameoJtagError>.Err(new CameoJtagError("VALIDATION", "No JTAG scan chain is attached."));

        Result<BsdlGpioBus, JtagError> created = BsdlGpioBus.Create(session, chain, tapIndex, EffectivePolicy());
        return created.TryGetValue(out BsdlGpioBus? bus, out JtagError? err)
            ? CameoResult<CameoGpioBus, CameoJtagError>.Ok(new CameoGpioBus(bus, ct))
            : CameoResult<CameoGpioBus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(err));
    }

    /// <summary>Records a boolean test assertion with caller file and line provenance.</summary>
    [Expose("assert_true")]
    public bool AssertTrue(string name, bool condition, string detail = "", [CallerSpan] ScriptSourceSpan? span = null)
    {
        assertions.Add(new CameoTestAssertion(
            name,
            condition,
            string.IsNullOrEmpty(detail) ? (condition ? "ok" : "expected true, got false") : detail,
            span?.File,
            span?.Line ?? 0));
        return condition;
    }

    /// <summary>Records an integer equality assertion with caller file and line provenance.</summary>
    [Expose("assert_eq")]
    public bool AssertEq(string name, int expected, int actual, string detail = "", [CallerSpan] ScriptSourceSpan? span = null)
    {
        bool ok = expected == actual;
        string msg = !string.IsNullOrEmpty(detail)
            ? detail
            : ok ? $"ok ({actual})" : $"expected {expected} (0x{expected:X}), got {actual} (0x{actual:X})";
        assertions.Add(new CameoTestAssertion(name, ok, msg, span?.File, span?.Line ?? 0));
        return ok;
    }

    /// <summary>Records a byte-sequence equality assertion with caller file and line provenance.</summary>
    [Expose("assert_bytes_eq")]
    public bool AssertBytesEq(string name, int[] expected, int[] actual, string detail = "", [CallerSpan] ScriptSourceSpan? span = null)
    {
        bool ok = expected.Length == actual.Length && expected.SequenceEqual(actual);
        string msg = !string.IsNullOrEmpty(detail)
            ? detail
            : ok
                ? $"ok ({actual.Length} bytes)"
                : $"expected [{string.Join(", ", expected.Select(b => $"0x{b:X2}"))}], got [{string.Join(", ", actual.Select(b => $"0x{b:X2}"))}]";
        assertions.Add(new CameoTestAssertion(name, ok, msg, span?.File, span?.Line ?? 0));
        return ok;
    }

    private PinSafetyPolicy EffectivePolicy() => new(forbidden);

    private bool HasExtest(out CameoJtagError? error)
    {
        if ((granted & JtagCapabilities.ExtestDrive) == JtagCapabilities.ExtestDrive)
        {
            error = null;
            return true;
        }

        error = new CameoJtagError("UNAUTHORIZED", "Virtual bus access requires capability ExtestDrive, which was not granted at startup.");
        return false;
    }
}
