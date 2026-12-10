using Cameo.Fst;
using JTAGForge.Buses;
using JTAGForge.Devices;
using JTAGForge.Simulation;
using JTAGForge.Tap;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>A virtual PCB with a session over a batch-counting transport.</summary>
internal sealed class CopperRig
{
    private CopperRig(VirtualPcbBoard board)
    {
        Board = board;
        Trace = new WireTraceRecorder(board.Transport);
        Session = new JtagChainSession(Trace);
    }

    public VirtualPcbBoard Board { get; }

    public WireTraceRecorder Trace { get; }

    public JtagChainSession Session { get; }

    public static CopperRig Create(params string[] faultSpecs)
    {
        var faults = faultSpecs.Select(s => Ok(BoardFault.TryParse(s))).ToList();
        return new CopperRig(Ok(VirtualPcbBoard.CreateCopperBench(faults)));
    }

    public BsdlSpiBus NorBus(BsrWaveformRecorder? recorder = null) =>
        Ok(BsdlSpiBus.Create(Session, Board.Chain, Board.TapIndex, Board.NorPins, Board.SafetyPolicy, recorder));

    public BsdlSpiBus NandBus() =>
        Ok(BsdlSpiBus.Create(Session, Board.Chain, Board.TapIndex, Board.NandPins, Board.SafetyPolicy));

    public BsdlNand8Bus OnfiBus() =>
        Ok(BsdlNand8Bus.Create(Session, Board.Chain, Board.TapIndex, Board.OnfiPins, Board.SafetyPolicy));

    public BsdlI2cBus I2cBus() =>
        Ok(BsdlI2cBus.Create(Session, Board.Chain, Board.TapIndex, Board.I2cPins, Board.SafetyPolicy));
}

/// <summary>SPI NOR and SPI NAND copper verification on the virtual PCB (simulated evidence, not bench results).</summary>
public class SpiCopperVerificationTests
{
    public static readonly TheoryData<string> NorFaults = new()
    {
        "open:CS_N", "open:SCK", "open:MOSI", "open:MISO",
        "stuck0:CS_N", "stuck1:CS_N", "stuck0:SCK", "stuck1:SCK", "stuck0:MOSI", "stuck1:MOSI", "stuck0:MISO", "stuck1:MISO",
        "short:MOSI:SCK", "short:CS_N:SCK", "short:MOSI:MISO", "open:L14", "stuck0:K15",
    };

    public static readonly TheoryData<string> NandFaults = new()
    {
        "open:NAND_CS_N", "open:SCK", "open:MOSI", "open:MISO",
        "stuck0:NAND_CS_N", "stuck1:NAND_CS_N", "stuck0:SCK", "stuck1:SCK", "stuck0:MOSI", "stuck1:MOSI", "stuck0:MISO", "stuck1:MISO",
        "short:MOSI:SCK", "short:NAND_CS_N:SCK", "short:MOSI:MISO",
    };

    /// <verifies id="JF-DEV-002"/>
    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task Healthy_spi_nor_passes_jedec_status_and_sfdp()
    {
        CopperRig r = CopperRig.Create();

        SpiNorCopperReport report = Ok(await JedecSpiNorVerifier.VerifyAsync(r.NorBus(), r.Board.NorExpectation, CancellationToken.None));

        Assert.Equal((byte)0xEF, report.ManufacturerId);
        Assert.Equal((byte)0x40, report.MemoryType);
        Assert.Equal((byte)0x16, report.CapacityCode);
        Assert.Equal((byte)0x00, report.StatusRegister);
        Assert.True(report.SfdpValid);
        Assert.Equal("SFDP", report.SfdpMagic);
        Assert.True(report.IdleMisoHigh);
    }

    /// <verifies id="JF-TAP-002"/>
    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task A_whole_spi_transfer_uses_exactly_one_transport_batch()
    {
        CopperRig r = CopperRig.Create();
        BsdlSpiBus bus = r.NorBus();
        Ok(await bus.SampleMisoIdleAsync(CancellationToken.None)); // arms EXTEST (one extra batch the first time)
        int before = r.Trace.BatchCount;

        byte[] id = Ok(await bus.TransferAsync(new byte[] { 0x9F }, 3, CancellationToken.None));

        Assert.Equal(before + 1, r.Trace.BatchCount);
        Assert.Equal(new byte[] { 0xEF, 0x40, 0x16 }, id);
        Assert.Equal(1 + (1 + 3) * 16 + 1, r.Trace.Entries[^1].ShiftedBits / r.Board.Model.BoundaryLength - 1);
    }

    /// <verifies id="JF-SIM-001"/>
    /// <verifies id="JF-DEV-002"/>
    [Theory]
    [MemberData(nameof(NorFaults))]
    public async Task Every_injected_spi_nor_copper_fault_is_caught(string fault)
    {
        CopperRig r = CopperRig.Create(fault);

        JtagError error = Err(await JedecSpiNorVerifier.VerifyAsync(r.NorBus(), r.Board.NorExpectation, CancellationToken.None));

        Assert.IsType<JtagError.DeviceMismatch>(error);
    }

    /// <verifies id="JF-DEV-002"/>
    [Fact]
    public async Task Healthy_spi_nand_passes_reset_id_and_feature_read()
    {
        CopperRig r = CopperRig.Create();

        SpiNandCopperReport report = Ok(await SpiNandVerifier.VerifyAsync(r.NandBus(), r.Board.NandExpectation, CancellationToken.None));

        Assert.Equal((byte)0xEF, report.ManufacturerId);
        Assert.Equal((byte)0xAA, report.DeviceId);
        Assert.Equal((byte)0x00, report.StatusFeature);
    }

    /// <verifies id="JF-SIM-001"/>
    /// <verifies id="JF-DEV-002"/>
    [Theory]
    [MemberData(nameof(NandFaults))]
    public async Task Every_injected_spi_nand_copper_fault_is_caught(string fault)
    {
        CopperRig r = CopperRig.Create(fault);

        JtagError error = Err(await SpiNandVerifier.VerifyAsync(r.NandBus(), r.Board.NandExpectation, CancellationToken.None));

        Assert.IsType<JtagError.DeviceMismatch>(error);
    }

    /// <verifies id="JF-DEV-002"/>
    [Fact]
    public async Task Without_expected_ids_an_empty_bus_is_still_rejected_as_all_ones_or_zeros()
    {
        foreach (string fault in new[] { "open:CS_N", "stuck0:MISO" })
        {
            CopperRig r = CopperRig.Create(fault);

            JtagError error = Err(await JedecSpiNorVerifier.VerifyAsync(r.NorBus(), new SpiNorExpectation(RequireSfdp: false), CancellationToken.None));

            var mismatch = Assert.IsType<JtagError.DeviceMismatch>(error);
            Assert.Contains(fault == "open:CS_N" ? "FF FF FF" : "00 00 00", mismatch.Actual);
        }
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public async Task Spi_bus_refuses_a_pin_the_fence_forbids_without_touching_hardware()
    {
        CopperRig r = CopperRig.Create();
        var bus = Ok(BsdlSpiBus.Create(r.Session, r.Board.Chain, 0, r.Board.NorPins, new PinSafetyPolicy(["SCK"])));

        JtagError error = Err(await bus.TransferAsync(new byte[] { 0x9F }, 3, CancellationToken.None));

        Assert.IsType<JtagError.SafetyViolation>(error);
        Assert.Equal(0, r.Trace.BatchCount);
    }

    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public void Bus_creation_rejects_unknown_pins_and_invalid_lengths()
    {
        CopperRig r = CopperRig.Create();

        Assert.IsType<JtagError.Validation>(Err(BsdlSpiBus.Create(
            r.Session, r.Board.Chain, 0, new SpiPinMap("NOPE", "SCK", "MOSI", "MISO"), r.Board.SafetyPolicy)));
        Assert.IsType<JtagError.Validation>(Err(BsdlSpiBus.Create(r.Session, r.Board.Chain, 3, r.Board.NorPins, r.Board.SafetyPolicy)));
        Assert.IsType<JtagError.Validation>(Err((r.Board.OnfiPins with { Io = ["NAND_IO(0)"] }).Validate()));
    }

    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task Zero_length_and_oversized_spi_transfers_are_validation_errors()
    {
        CopperRig r = CopperRig.Create();
        BsdlSpiBus bus = r.NorBus();

        Assert.IsType<JtagError.Validation>(Err(await bus.TransferAsync(ReadOnlyMemory<byte>.Empty, 0, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await bus.TransferAsync(new byte[] { 1 }, -1, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await bus.TransferAsync(new byte[] { 1 }, 70_000, CancellationToken.None)));
        Assert.Equal(0, r.Trace.BatchCount);
    }

    /// <verifies id="JF-OBS-002"/>
    [Fact]
    public async Task Spi_run_exports_a_readable_fst_waveform()
    {
        CopperRig r = CopperRig.Create();
        var recorder = new BsrWaveformRecorder(100);
        Ok(await JedecSpiNorVerifier.VerifyAsync(r.NorBus(recorder), r.Board.NorExpectation, CancellationToken.None));
        string path = Path.Combine(Path.GetTempPath(), $"jtagforge-{Guid.NewGuid():N}.fst");

        try
        {
            FstExportSummary summary = Ok(recorder.Export(path, "spi"));

            Assert.Equal(4, summary.Signals);
            Assert.True(summary.Steps > 200);
            using var reader = new FstReader(path);
            FstSignal cs = reader.Find("spi.CS_N")!;
            FstSignal sck = reader.Find("spi.SCK")!;
            FstSignal miso = reader.Find("spi.MISO")!;
            Assert.NotNull(cs);
            Assert.NotNull(sck);
            Assert.NotNull(miso);
            var traces = reader.Read([cs.Handle, sck.Handle, miso.Handle]);

            // Chip select falls and rises once per transfer (idle sample + 3 transfers), and the clock toggles many times.
            Assert.Contains(traces[cs.Handle].Values, v => v[0] == (byte)'0');
            Assert.Contains(traces[cs.Handle].Values, v => v[0] == (byte)'1');
            Assert.True(traces[sck.Handle].Times.Count > 100);
            Assert.Contains(traces[miso.Handle].Values, v => v[0] == (byte)'0');
            Assert.Contains(traces[miso.Handle].Values, v => v[0] == (byte)'1');
            Assert.Equal(summary.EndTimeNs, (ulong)(summary.Steps - 1) * 100);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <verifies id="JF-OBS-002"/>
    [Fact]
    public void Empty_recording_and_bad_path_are_validation_errors()
    {
        Assert.IsType<JtagError.Validation>(Err(new BsrWaveformRecorder().Export(Path.Combine(Path.GetTempPath(), "x.fst"), "s")));
        var recorder = new BsrWaveformRecorder();
        recorder.AddStep(new Dictionary<string, bool> { ["A"] = true });
        Assert.IsType<JtagError.Validation>(Err(recorder.Export(Path.Combine(Path.GetTempPath(), "bad\0name.fst"), "s")));
    }
}
