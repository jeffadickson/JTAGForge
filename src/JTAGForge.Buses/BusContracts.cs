using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>SPI clock polarity and phase. Only mode 0 (CPOL 0, CPHA 0) is implemented.</summary>
public enum SpiMode
{
    /// <summary>Clock idles low; data sampled on the rising edge and changed on the falling edge.</summary>
    Mode0,
}

/// <summary>Pins (BSDL port names or package pins) that form an SPI bus on the scanned device.</summary>
/// <param name="ChipSelectN">Active-low chip select (driven).</param>
/// <param name="Clock">Clock (driven).</param>
/// <param name="Mosi">Master-out data (driven).</param>
/// <param name="Miso">Master-in data (observed).</param>
public sealed record class SpiPinMap(string ChipSelectN, string Clock, string Mosi, string Miso);

/// <summary>Pins that form an 8-bit asynchronous ONFI NAND bus.</summary>
/// <param name="CeN">Chip enable, active low.</param>
/// <param name="Cle">Command latch enable.</param>
/// <param name="Ale">Address latch enable.</param>
/// <param name="WeN">Write enable, active low.</param>
/// <param name="ReN">Read enable, active low.</param>
/// <param name="RbN">Ready/busy (observed; low = busy).</param>
/// <param name="Io">Eight data pins, least significant bit first.</param>
public sealed record class Nand8PinMap(string CeN, string Cle, string Ale, string WeN, string ReN, string RbN, IReadOnlyList<string> Io)
{
    /// <summary>Checks that exactly eight distinct IO pins are named.</summary>
    public Result<Nand8PinMap, JtagError> Validate() =>
        Io.Count != 8 || Io.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 8
            ? new JtagError.Validation("io", "A NAND8 pin map needs exactly eight distinct IO pins.")
            : this;
}

/// <summary>Pins that form an I2C bus (both open-drain).</summary>
/// <param name="Scl">Clock.</param>
/// <param name="Sda">Data.</param>
public sealed record class I2cPinMap(string Scl, string Sda);

/// <summary>Levels seen on an I2C bus with both lines released.</summary>
/// <param name="SclHigh">True when SCL reads high.</param>
/// <param name="SdaHigh">True when SDA reads high.</param>
public sealed record class I2cIdleState(bool SclHigh, bool SdaHigh);

/// <summary>
/// SPI master. Implementations may bit-bang boundary-scan pins or use an accelerated bridge; device drivers do not care.
/// <satisfies id="JF-BUS-001"/>
/// <satisfies id="JF-BUS-002"/>
/// </summary>
public interface ISpiBus
{
    /// <summary>Releases chip select and reads MISO while idle.</summary>
    ValueTask<Result<bool, JtagError>> SampleMisoIdleAsync(CancellationToken cancellationToken);

    /// <summary>Asserts chip select, sends <paramref name="tx"/>, reads <paramref name="rxLength"/> bytes and releases chip select.</summary>
    ValueTask<Result<byte[], JtagError>> TransferAsync(ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken);
}

/// <summary>
/// 8-bit asynchronous ONFI NAND bus master.
/// <satisfies id="JF-BUS-001"/>
/// <satisfies id="JF-BUS-002"/>
/// </summary>
public interface INand8Bus
{
    /// <summary>Reads R/B# (true = ready/high).</summary>
    ValueTask<Result<bool, JtagError>> SampleReadyBusyAsync(CancellationToken cancellationToken);

    /// <summary>Issues one command cycle.</summary>
    ValueTask<Result<Unit, JtagError>> SendCommandAsync(byte command, CancellationToken cancellationToken);

    /// <summary>Issues address cycles.</summary>
    ValueTask<Result<Unit, JtagError>> SendAddressAsync(ReadOnlyMemory<byte> address, CancellationToken cancellationToken);

    /// <summary>Reads <paramref name="count"/> data bytes.</summary>
    ValueTask<Result<byte[], JtagError>> ReadBytesAsync(int count, CancellationToken cancellationToken);

    /// <summary>Deasserts chip enable and releases the bus.</summary>
    ValueTask<Result<Unit, JtagError>> DeassertCeAsync(CancellationToken cancellationToken);
}

/// <summary>
/// I2C master over open-drain pins.
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public interface II2cBus
{
    /// <summary>Releases both lines and reads their levels.</summary>
    ValueTask<Result<I2cIdleState, JtagError>> SampleBusIdleAsync(CancellationToken cancellationToken);

    /// <summary>Addresses a 7-bit device for writing and reports whether it acknowledged.</summary>
    ValueTask<Result<bool, JtagError>> ProbeAddressAsync(byte address7, CancellationToken cancellationToken);

    /// <summary>Writes <paramref name="tx"/>, then (if <paramref name="rxLength"/> is above zero) repeated-starts and reads.</summary>
    ValueTask<Result<byte[], JtagError>> WriteReadAsync(byte address7, ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken);
}

/// <summary>
/// Opens buses backed by something faster than pin bit-banging (an FPGA bridge or an embedded agent) behind the same contracts.
/// <satisfies id="JF-BUS-002"/>
/// </summary>
public interface IBusAccelerator
{
    /// <summary>Accelerator name for diagnostics.</summary>
    string Name { get; }

    /// <summary>Opens an accelerated SPI bus.</summary>
    ValueTask<Result<ISpiBus, JtagError>> OpenSpiAsync(SpiPinMap pins, CancellationToken cancellationToken);

    /// <summary>Opens an accelerated NAND bus.</summary>
    ValueTask<Result<INand8Bus, JtagError>> OpenNand8Async(Nand8PinMap pins, CancellationToken cancellationToken);
}
