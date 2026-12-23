using Cameo.Runtime.Interop;
using JTAGForge.Bsdl;
using JTAGForge.Buses;
using JTAGForge.Devices;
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
    private readonly CameoBoard? board;
    private readonly CancellationToken ct;
    private bool targetConfirmed;
    private readonly List<CameoTestAssertion> assertions = [];
    private CameoBoardConfig boardConfig;

    /// <summary>Creates a read-only preflight host module bound to <paramref name="policy"/>.</summary>
    public JtagHostModule(PinSafetyPolicy policy)
        : this(policy, JtagCapabilities.ReadOnly, null, null, null, null, "preflight", true, null, null, CancellationToken.None)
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
        CameoBoard? board,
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
        this.board = board;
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
        if (mode is < 0 or > 3)
            return CameoResult<CameoSpiBus, CameoJtagError>.Err(new CameoJtagError("VALIDATION", $"SPI mode must be 0..3, got {mode}."));

        return OpenSpi(new SpiPinMap(csN, sck, string.IsNullOrWhiteSpace(mosi) ? null : mosi, miso, (SpiMode)mode), tapIndex);
    }

    private CameoResult<CameoSpiBus, CameoJtagError> OpenSpi(SpiPinMap pins, int tapIndex) =>
        Open(tapIndex, pins.Mosi is null ? [pins.ChipSelectN, pins.Clock] : [pins.ChipSelectN, pins.Clock, pins.Mosi], [pins.Miso], pins.ChipSelectN,
            (s, policy, holds) => BsdlSpiBus.Create(s, chain, tapIndex, pins, policy, recorder, holds), bus => new CameoSpiBus(bus, granted, ct));

    /// <summary>Opens a fence-checked 8-bit parallel ONFI NAND bus on the specified pins (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    [Expose("nand8")]
    public CameoResult<CameoNand8Bus, CameoJtagError> Nand8(
        string ceN, string cle, string ale, string weN, string reN, string rbN, string[] ioPins, int tapIndex = 0)
    {
        return OpenNand(new Nand8PinMap(ceN, cle, ale, weN, reN, rbN, ioPins ?? []), tapIndex);
    }

    private CameoResult<CameoNand8Bus, CameoJtagError> OpenNand(Nand8PinMap pins, int tapIndex) =>
        Open(tapIndex, [pins.CeN, pins.Cle, pins.Ale, pins.WeN, pins.ReN, .. pins.Io], [pins.RbN], pins.CeN,
            (s, policy, holds) => BsdlNand8Bus.Create(s, chain, tapIndex, pins, policy, holds), bus => new CameoNand8Bus(bus, granted, ct));

    /// <summary>Opens an asynchronous parallel memory bus: address and data pins with A0 and D0 first (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    [Expose("parallel")]
    public CameoResult<CameoParallelBus, CameoJtagError> Parallel(
        string ceN, string oeN, string weN, string[] addressPins, string[] dataPins, int tapIndex = 0) =>
        OpenParallel(new ParallelPinMap(ceN, oeN, weN, addressPins ?? [], dataPins ?? []), tapIndex);

    private CameoResult<CameoParallelBus, CameoJtagError> OpenParallel(ParallelPinMap pins, int tapIndex) =>
        Open(tapIndex, [pins.CeN, pins.OeN, pins.WeN, .. pins.Address, .. pins.Data], [], pins.CeN,
            (s, policy, holds) => BsdlParallelBus.Create(s, chain, tapIndex, pins, policy, holds), bus => new CameoParallelBus(bus, granted, ct));

    /// <summary>Opens a fence-checked open-drain I2C master on <paramref name="scl"/> and <paramref name="sda"/> (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    [Expose("i2c")]
    public CameoResult<CameoI2cBus, CameoJtagError> I2c(string scl, string sda, int tapIndex = 0) => OpenI2c(new I2cPinMap(scl, sda), tapIndex);

    private CameoResult<CameoI2cBus, CameoJtagError> OpenI2c(I2cPinMap pins, int tapIndex) =>
        Open(tapIndex, [pins.Scl, pins.Sda], [], null,
            (s, policy, holds) => BsdlI2cBus.Create(s, chain, tapIndex, pins, policy, holds), bus => new CameoI2cBus(bus, granted, ct));

    /// <summary>Opens a fence-checked boundary-scan GPIO bus on <paramref name="tapIndex"/> (requires <see cref="JtagCapabilities.ExtestDrive"/>).</summary>
    [Expose("gpio")]
    public CameoResult<CameoGpioBus, CameoJtagError> Gpio(int tapIndex = 0) =>
        Open(tapIndex, [], [], null, (s, policy, holds) => BsdlGpioBus.Create(s, chain, tapIndex, policy, holds), bus => new CameoGpioBus(bus, ct));

    /// <summary>Lists the chips described in the board file.</summary>
    [Expose("chips")]
    public CameoBoardChipInfo[] Chips() =>
        [.. (board?.Chips ?? []).Select(c => new CameoBoardChipInfo(c.Name, c.Kind, c.SizeBytes, c.PageBytes, c.Address ?? -1))];

    /// <summary>Checks the copper to every described chip, or one, without changing stored data or outputs.</summary>
    [Expose("check_chips")]
    public CameoResult<CameoChipCheckReport, CameoJtagError> CheckChips(string chip = "")
    {
        if (NotReady() is { } problem)
            return CameoResult<CameoChipCheckReport, CameoJtagError>.Err(problem);
        if (board is null)
            return CameoInteropHelpers.Fail<CameoChipCheckReport>("VALIDATION", NoBoard);
        return CameoInteropHelpers.Run(board.Check(session!, EffectivePolicy(), string.IsNullOrWhiteSpace(chip) ? null : chip, ct), results =>
        {
            int Count(ChipCheckOutcome outcome) => results.Count(r => r.Outcome == outcome);
            return new CameoChipCheckReport(Count(ChipCheckOutcome.Pass), Count(ChipCheckOutcome.Fail), Count(ChipCheckOutcome.Inconclusive),
                Count(ChipCheckOutcome.NotTested), [.. results.Select(CameoInteropHelpers.ToCheck)]);
        });
    }

    /// <summary>Opens the SPI bus of a described chip.</summary>
    [Expose("chip_spi")]
    public CameoResult<CameoSpiBus, CameoJtagError> ChipSpi(string name) =>
        FindChip(name, c => c.Spi, "an SPI chip", out SpiPinMap? pins) is { } problem ? CameoResult<CameoSpiBus, CameoJtagError>.Err(problem) : OpenSpi(pins!, board!.TapIndex);

    /// <summary>Opens the parallel NAND described as <c>onfiNand</c>.</summary>
    [Expose("chip_nand8")]
    public CameoResult<CameoNand8Bus, CameoJtagError> ChipNand8(string name = "onfiNand") =>
        FindChip(name, c => c.Nand, "a parallel NAND", out Nand8PinMap? pins) is { } problem ? CameoResult<CameoNand8Bus, CameoJtagError>.Err(problem) : OpenNand(pins!, board!.TapIndex);

    /// <summary>Opens the I2C bus of a described chip, or the described bus itself.</summary>
    [Expose("chip_i2c")]
    public CameoResult<CameoI2cBus, CameoJtagError> ChipI2c(string name = "i2c") =>
        FindChip(name, c => c.I2c, "on I2C", out I2cPinMap? pins) is { } problem ? CameoResult<CameoI2cBus, CameoJtagError>.Err(problem) : OpenI2c(pins!, board!.TapIndex);

    /// <summary>Opens the bus of a described parallel memory.</summary>
    [Expose("chip_parallel")]
    public CameoResult<CameoParallelBus, CameoJtagError> ChipParallel(string name) =>
        FindChip(name, c => c.Parallel, "a parallel memory", out ParallelPinMap? pins) is { } problem ? CameoResult<CameoParallelBus, CameoJtagError>.Err(problem) : OpenParallel(pins!, board!.TapIndex);

    /// <summary>Succeeds only when the run may change stored data. Drivers call it before sending their own write commands.</summary>
    [Expose("require_flash_write")]
    public CameoResult<bool, CameoJtagError> RequireFlashWrite() =>
        CameoInteropHelpers.WriteDenied(granted) is { } denied ? CameoResult<bool, CameoJtagError>.Err(denied) : CameoResult<bool, CameoJtagError>.Ok(true);

    private const string NoBoard = "No chips are described. Add a devices section to the board file and pass it with --board-file.";

    private CameoJtagError? FindChip<TPins>(string name, Func<CameoBoardChip, TPins?> select, string what, out TPins? pins)
        where TPins : class
    {
        pins = null;
        if (NotReady() is { } problem)
            return problem;
        if (board is null)
            return new CameoJtagError("VALIDATION", NoBoard);
        CameoBoardChip? chip = board.Chips.FirstOrDefault(c => string.Equals(c.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (chip is null)
            return new CameoJtagError("VALIDATION", $"No chip is named '{name}'. Described chips: {string.Join(", ", board.Chips.Select(c => c.Name))}.");
        pins = select(chip);
        return pins is null ? new CameoJtagError("VALIDATION", $"'{chip.Name}' ({chip.Kind}) is not {what}.") : null;
    }

    /// <summary>The reason a pin may not be driven yet, or null. On a real probe with a board file this confirms the chain once.</summary>
    private CameoJtagError? NotReady()
    {
        if (!HasExtest(out CameoJtagError? denied))
            return denied;
        if (session is null || chain.Count == 0)
            return new CameoJtagError("VALIDATION", "No JTAG scan chain is attached.");
        if (targetConfirmed || board?.ConfirmTarget is not { } confirm)
            return null;
        if (confirm(session, ct).AsTask().GetAwaiter().GetResult().TryGetError(out JtagError? error))
            return CameoInteropHelpers.ToCameoError(error);
        targetConfirmed = true;
        return null;
    }

    private CameoResult<TBus, CameoJtagError> Open<TNative, TBus>(
        int tapIndex, string[] driven, string[] sensed, string? select,
        Func<JtagChainSession, PinSafetyPolicy, IReadOnlyDictionary<string, bool>, Result<TNative, JtagError>> create, Func<TNative, TBus> wrap)
        where TNative : class
    {
        if (NotReady() is { } problem)
            return CameoResult<TBus, CameoJtagError>.Err(problem);
        PinSafetyPolicy policy = EffectivePolicy();
        foreach (string pin in driven)
        {
            if (policy.CheckCanDrive(pin).TryGetError(out JtagError? fenceErr))
                return CameoResult<TBus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(fenceErr));
        }

        return create(session!, policy, HoldsFor(tapIndex, select, [.. driven, .. sensed])).TryGetValue(out TNative? bus, out JtagError? error)
            ? CameoResult<TBus, CameoJtagError>.Ok(wrap(bus))
            : CameoResult<TBus, CameoJtagError>.Err(CameoInteropHelpers.ToCameoError(error));
    }

    /// <summary>
    /// Pins to hold while a bus is used: a described chip's own holds, and every other described chip's select high, so that
    /// a chip sharing the bus, such as a DAC, never takes the traffic as its own.
    /// </summary>
    private Dictionary<string, bool> HoldsFor(int tapIndex, string? select, string[] own)
    {
        var holds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (board is null || tapIndex != board.TapIndex || tapIndex >= chain.Count || chain[tapIndex].Model is not { } model)
            return holds;

        var graph = new BsdlCellGraph(model);
        string Identity(string pin) => graph.TryGetPin(pin, out PinCellBinding? binding) ? binding.PortName : pin;
        var taken = own.Select(Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
        CameoBoardChip? chip = select is null ? null : board.Chips.FirstOrDefault(c => c.Select is { } s
            && string.Equals(Identity(s), Identity(select), StringComparison.OrdinalIgnoreCase));
        foreach ((string pin, bool level) in (chip?.Holds ?? new Dictionary<string, bool>())
            .Concat(board.Chips.Where(c => c.Select is not null).Select(c => KeyValuePair.Create(c.Select!, true))))
        {
            if (taken.Add(Identity(pin)))
                holds[pin] = level;
        }

        return holds;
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
