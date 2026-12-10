using JTAGForge.Buses;
using JTAGForge.Devices;
using JTAGForge.Simulation;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>ONFI NAND and I2C copper verification on the virtual PCB (simulated evidence, not bench results).</summary>
public class OnfiAndI2cCopperVerificationTests
{
    /// <summary>
    /// Pin faults a read-only ONFI ID/status/parameter-page test can detect. CE# stuck low is deliberately absent: the chip is
    /// simply always selected, which is functionally invisible without writing.
    /// </summary>
    public static TheoryData<string> OnfiFaults()
    {
        var faults = new TheoryData<string>
        {
            "open:NAND_CE_N", "open:NAND_CLE", "open:NAND_ALE", "open:NAND_WE_N", "open:NAND_RE_N", "open:NAND_RB_N",
            "stuck1:NAND_CE_N", "stuck0:NAND_CLE", "stuck1:NAND_CLE", "stuck0:NAND_ALE", "stuck1:NAND_ALE",
            "stuck0:NAND_WE_N", "stuck1:NAND_WE_N", "stuck0:NAND_RE_N", "stuck1:NAND_RE_N", "stuck0:NAND_RB_N", "stuck1:NAND_RB_N",
            "short:NAND_WE_N:NAND_RE_N", "short:NAND_CLE:NAND_ALE", "open:A12", "open:G1",
        };
        for (int i = 0; i < 8; i++)
        {
            faults.Add($"open:NAND_IO({i})");
            faults.Add($"stuck0:NAND_IO({i})");
            faults.Add($"stuck1:NAND_IO({i})");
        }

        for (int i = 0; i < 7; i++)
            faults.Add($"short:NAND_IO({i}):NAND_IO({i + 1})");
        return faults;
    }

    public static TheoryData<string> I2cFaults() =>
    [
        "open:I2C_SCL", "open:I2C_SDA", "stuck0:I2C_SCL", "stuck0:I2C_SDA", "stuck1:I2C_SCL", "stuck1:I2C_SDA", "short:I2C_SCL:I2C_SDA",
    ];

    /// <verifies id="JF-DEV-003"/>
    [Fact]
    public async Task Healthy_onfi_nand_passes_reset_signature_id_status_and_parameter_page_crc()
    {
        CopperRig r = CopperRig.Create();

        OnfiNandCopperReport report = Ok(await OnfiNand8Verifier.VerifyAsync(r.OnfiBus(), r.Board.OnfiExpectation, CancellationToken.None));

        Assert.Equal("ONFI", report.OnfiSignature);
        Assert.Equal((byte)0x2C, report.ManufacturerId);
        Assert.Equal((byte)0xF1, report.DeviceId);
        Assert.Equal((byte)0xE0, report.StatusRegister);
        Assert.True(report.ReadyBusyObservedReady);
        Assert.True(report.BusyObserved);
        Assert.True(report.ParameterPageCrcValid);
        Assert.Equal(report.ComputedCrc, report.ExpectedCrc);
    }

    /// <verifies id="JF-DEV-003"/>
    [Fact]
    public void Onfi_crc16_uses_polynomial_8005_with_initial_value_4F4E()
    {
        // Independent bitwise reference built here from the specification parameters, not from the production helper.
        static ushort Reference(byte[] data)
        {
            int crc = 0x4F4E;
            foreach (byte b in data)
            {
                for (int bit = 7; bit >= 0; bit--)
                {
                    bool input = ((b >> bit) & 1) != 0;
                    bool top = (crc & 0x8000) != 0;
                    crc = (crc << 1) & 0xFFFF;
                    if (input ^ top)
                        crc ^= 0x8005;
                }
            }

            return (ushort)crc;
        }

        byte[] sample = [.. Enumerable.Range(0, 254).Select(i => (byte)(i * 7 + 3))];
        Assert.Equal(Reference(sample), OnfiNand8Verifier.ComputeOnfiCrc16(sample));
        Assert.Equal((ushort)0x4F4E, OnfiNand8Verifier.ComputeOnfiCrc16([]));
        byte[] flipped = (byte[])sample.Clone();
        flipped[100] ^= 0x04;
        Assert.NotEqual(OnfiNand8Verifier.ComputeOnfiCrc16(sample), OnfiNand8Verifier.ComputeOnfiCrc16(flipped));
    }

    /// <verifies id="JF-SIM-001"/>
    /// <verifies id="JF-DEV-003"/>
    [Theory]
    [MemberData(nameof(OnfiFaults))]
    public async Task Every_injected_onfi_copper_fault_is_caught(string fault)
    {
        CopperRig r = CopperRig.Create(fault);

        JtagError error = Err(await OnfiNand8Verifier.VerifyAsync(r.OnfiBus(), r.Board.OnfiExpectation, CancellationToken.None));

        Assert.IsType<JtagError.DeviceMismatch>(error);
    }

    /// <verifies id="JF-DEV-003"/>
    [Fact]
    public async Task Ce_stuck_low_is_not_detectable_by_a_read_only_test_and_is_documented_as_such()
    {
        CopperRig r = CopperRig.Create("stuck0:NAND_CE_N");

        Assert.True((await OnfiNand8Verifier.VerifyAsync(r.OnfiBus(), r.Board.OnfiExpectation, CancellationToken.None)).IsOk);
    }

    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task Nand_bus_operations_each_use_one_batch_and_read_back_what_the_chip_serves()
    {
        CopperRig r = CopperRig.Create();
        var bus = r.OnfiBus();
        Ok(await bus.DeassertCeAsync(CancellationToken.None)); // arms EXTEST
        int before = r.Trace.BatchCount;

        Ok(await bus.SendCommandAsync(0x90, CancellationToken.None));
        Ok(await bus.SendAddressAsync(new byte[] { 0x20 }, CancellationToken.None));
        byte[] sig = Ok(await bus.ReadBytesAsync(4, CancellationToken.None));
        bool ready = Ok(await bus.SampleReadyBusyAsync(CancellationToken.None));

        Assert.Equal(before + 4, r.Trace.BatchCount);
        Assert.Equal("ONFI"u8.ToArray(), sig);
        Assert.True(ready);
    }

    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task Nand_bus_validates_arguments_and_pin_maps()
    {
        CopperRig r = CopperRig.Create();
        var bus = r.OnfiBus();

        Assert.IsType<JtagError.Validation>(Err(await bus.ReadBytesAsync(0, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await bus.ReadBytesAsync(1 << 20, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await bus.SendAddressAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(BsdlNand8Bus.Create(
            r.Session, r.Board.Chain, 0, r.Board.OnfiPins with { RbN = "NOPE" }, r.Board.SafetyPolicy)));
        Assert.Equal(0, r.Trace.BatchCount);
    }

    /// <verifies id="JF-DEV-001"/>
    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task I2c_scan_of_the_full_address_range_finds_only_the_device_at_0x50()
    {
        CopperRig r = CopperRig.Create();

        I2cScanReport report = Ok(await I2cBusScanner.ScanAsync(r.I2cBus(), I2cBusScanner.DefaultAddresses, r.Board.ExpectedI2cAddresses, CancellationToken.None));

        Assert.Equal(new byte[] { 0x50 }, report.FoundAddresses);
        Assert.Equal(0x70, report.ProbedCount);
        Assert.True(report.SclHighIdle);
        Assert.True(report.SdaHighIdle);
    }

    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task I2c_register_write_then_repeated_start_read_round_trips()
    {
        CopperRig r = CopperRig.Create();
        var bus = r.I2cBus();

        byte[] initial = Ok(await bus.WriteReadAsync(0x50, new byte[] { 0x10 }, 3, CancellationToken.None));
        Ok(await bus.WriteReadAsync(0x50, new byte[] { 0x20, 0xDE, 0xAD, 0xBE }, 0, CancellationToken.None));
        byte[] written = Ok(await bus.WriteReadAsync(0x50, new byte[] { 0x20 }, 3, CancellationToken.None));

        Assert.Equal(new byte[] { 0x10 ^ 0x5A, 0x11 ^ 0x5A, 0x12 ^ 0x5A }, initial);
        Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE }, written);
    }

    /// <verifies id="JF-BUS-001"/>
    [Fact]
    public async Task I2c_missing_device_is_a_nack_and_bad_arguments_are_validation_errors()
    {
        CopperRig r = CopperRig.Create();
        var bus = r.I2cBus();

        Assert.False(Ok(await bus.ProbeAddressAsync(0x51, CancellationToken.None)));
        Assert.IsType<JtagError.DeviceMismatch>(Err(await bus.WriteReadAsync(0x51, new byte[] { 0 }, 1, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await bus.ProbeAddressAsync(0x80, CancellationToken.None)));
        Assert.IsType<JtagError.Validation>(Err(await bus.WriteReadAsync(0x50, ReadOnlyMemory<byte>.Empty, 0, CancellationToken.None)));
    }

    /// <verifies id="JF-SIM-001"/>
    /// <verifies id="JF-DEV-001"/>
    [Theory]
    [MemberData(nameof(I2cFaults))]
    public async Task Every_injected_i2c_copper_fault_is_caught(string fault)
    {
        CopperRig r = CopperRig.Create(fault);

        JtagError error = Err(await I2cBusScanner.ScanAsync(r.I2cBus(), new byte[] { 0x50, 0x51 }, r.Board.ExpectedI2cAddresses, CancellationToken.None));

        Assert.IsType<JtagError.DeviceMismatch>(error);
    }

    /// <verifies id="JF-SIM-001"/>
    [Fact]
    public void Fault_specs_parse_and_unknown_pins_are_rejected()
    {
        Assert.Equal(new BoardFault.Open("MISO"), Ok(BoardFault.TryParse("open:MISO")));
        Assert.Equal(new BoardFault.StuckAt("SCK", false), Ok(BoardFault.TryParse("stuck0:SCK")));
        Assert.Equal(new BoardFault.StuckAt("SCK", true), Ok(BoardFault.TryParse("STUCK1:SCK")));
        Assert.Equal(new BoardFault.BridgeShort("MOSI", "SCK"), Ok(BoardFault.TryParse("short:MOSI:SCK")));
        Assert.Equal(2, Ok(BoardFault.ParseList("open:MISO, stuck0:SCK")).Count);
        Assert.Empty(Ok(BoardFault.ParseList(null)));
        foreach (string bad in new[] { "", "open", "open:", "short:A", "melt:SCK", "stuck0:A:B" })
            Assert.IsType<JtagError.Validation>(Err(BoardFault.TryParse(bad)));
        Assert.IsType<JtagError.Validation>(Err(VirtualPcbBoard.CreateCopperBench([new BoardFault.Open("NOT_A_PIN")])));
    }
}
