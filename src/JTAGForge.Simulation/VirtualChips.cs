using System.Text;
using JTAGForge.Devices;

namespace JTAGForge.Simulation;

/// <summary>A pin-level behavioral chip on the virtual board. Evaluated once per boundary-register update.</summary>
internal interface IVirtualChip
{
    /// <summary>Reacts to the levels of its input nets (chip-side view, without any chip driver).</summary>
    void Evaluate(Func<string, bool> input);

    /// <summary>Level this chip drives onto <paramref name="net"/>, or null when it releases the net.</summary>
    bool? Drive(string net);
}

/// <summary>SPI mode 0 slave: samples MOSI on the rising edge, changes MISO on the falling edge.</summary>
internal abstract class VirtualSpiSlave(string csNet, string sckNet, string mosiNet, string misoNet) : IVirtualChip
{
    protected enum SpiAction
    {
        NeedMore,
        Respond,
        Ignore,
    }

    private readonly List<byte> received = [];
    private byte[]? output;
    private int outputBit;
    private int shift;
    private int bits;
    private bool ignored;
    private bool miso;
    private bool misoDriven;
    private bool prevCs = true;
    private bool prevSck;

    protected abstract (SpiAction Action, byte[] Response) OnByte(IReadOnlyList<byte> bytes);

    public void Evaluate(Func<string, bool> input)
    {
        bool cs = input(csNet);
        bool sck = input(sckNet);
        bool mosi = input(mosiNet);

        if (cs)
        {
            Reset();
            prevCs = true;
            prevSck = sck;
            return;
        }

        if (prevCs)
            Reset();

        bool rising = sck && !prevSck;
        bool falling = !sck && prevSck;

        if (rising && output is null && !ignored)
        {
            shift = (shift << 1) | (mosi ? 1 : 0);
            bits++;
            if (bits == 8)
            {
                received.Add((byte)shift);
                bits = 0;
                shift = 0;
                (SpiAction action, byte[] response) = OnByte(received);
                if (action == SpiAction.Respond)
                {
                    output = response;
                    outputBit = 0;
                }
                else if (action == SpiAction.Ignore)
                {
                    ignored = true;
                }
            }
        }

        if (falling)
        {
            if (output is null)
            {
                misoDriven = false;
            }
            else
            {
                int index = outputBit / 8;
                miso = index < output.Length && ((output[index] >> (7 - (outputBit % 8))) & 1) != 0;
                misoDriven = true;
                outputBit++;
            }
        }

        prevCs = false;
        prevSck = sck;
    }

    public bool? Drive(string net) => net == misoNet && misoDriven ? miso : null;

    private void Reset()
    {
        received.Clear();
        output = null;
        outputBit = 0;
        shift = 0;
        bits = 0;
        ignored = false;
        misoDriven = false;
    }
}

/// <summary>Winbond W25Q32-like JEDEC SPI NOR (EF 40 16) with a JESD216 SFDP header.</summary>
internal sealed class VirtualSpiNorChip(string cs, string sck, string mosi, string miso) : VirtualSpiSlave(cs, sck, mosi, miso)
{
    private static readonly byte[] Sfdp = BuildSfdp();

    private static byte[] BuildSfdp()
    {
        byte[] table = new byte[256];
        Array.Fill(table, (byte)0xFF);
        byte[] header = [0x53, 0x46, 0x44, 0x50, 0x06, 0x01, 0x00, 0xFF, 0x00, 0x06, 0x01, 0x10, 0x30, 0x00, 0x00, 0xFF];
        header.CopyTo(table, 0);
        return table;
    }

    protected override (SpiAction Action, byte[] Response) OnByte(IReadOnlyList<byte> bytes)
    {
        switch (bytes[0])
        {
            case 0x9F:
                return (SpiAction.Respond, [0xEF, 0x40, 0x16]);
            case 0x05:
                return (SpiAction.Respond, [0x00]);
            case 0x5A:
                if (bytes.Count < 5)
                    return (SpiAction.NeedMore, []);
                int address = (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
                byte[] data = new byte[Sfdp.Length];
                for (int i = 0; i < data.Length; i++)
                    data[i] = Sfdp[(address + i) % Sfdp.Length];
                return (SpiAction.Respond, data);
            default:
                return (SpiAction.Ignore, []);
        }
    }
}

/// <summary>Winbond W25N-like SPI NAND (EF AA 21): Reset, Read ID with a dummy byte, Get Feature.</summary>
internal sealed class VirtualSpiNandChip(string cs, string sck, string mosi, string miso) : VirtualSpiSlave(cs, sck, mosi, miso)
{
    protected override (SpiAction Action, byte[] Response) OnByte(IReadOnlyList<byte> bytes)
    {
        switch (bytes[0])
        {
            case 0x9F:
                return bytes.Count < 2 ? (SpiAction.NeedMore, []) : (SpiAction.Respond, [0xEF, 0xAA, 0x21]);
            case 0x0F:
                return bytes.Count < 2 ? (SpiAction.NeedMore, []) : (SpiAction.Respond, [0x00]);
            default:
                return (SpiAction.Ignore, []);
        }
    }
}

/// <summary>Micron-like 8-bit asynchronous ONFI NAND: Reset, Read ID (0x20 = "ONFI", 0x00 = ID), Status, Parameter Page.</summary>
internal sealed class VirtualOnfiNand8Chip : IVirtualChip
{
    private static readonly byte[] ParameterPage = BuildParameterPage();

    private readonly string ce;
    private readonly string cle;
    private readonly string ale;
    private readonly string we;
    private readonly string re;
    private readonly string rb;
    private readonly string[] io;
    private readonly List<byte> address = [];
    private byte command;
    private byte[]? output;
    private int outputPos;
    private int busy;
    private byte? ioOut;
    private bool prevWe = true;
    private bool prevRe = true;

    public VirtualOnfiNand8Chip(string ce, string cle, string ale, string we, string re, string rb, IReadOnlyList<string> io)
    {
        this.ce = ce;
        this.cle = cle;
        this.ale = ale;
        this.we = we;
        this.re = re;
        this.rb = rb;
        this.io = [.. io];
    }

    private static byte[] BuildParameterPage()
    {
        byte[] page = new byte[256];
        Encoding.ASCII.GetBytes("ONFI").CopyTo(page, 0);
        page[4] = 0x02;
        page[6] = 0x18;
        Encoding.ASCII.GetBytes("MICRON      ").CopyTo(page, 32);
        Encoding.ASCII.GetBytes("MT29F1G08ABAEAWP    ").CopyTo(page, 44);
        page[64] = 0x2C;
        page[80] = 0x00;
        page[81] = 0x08; // 2048 data bytes per page
        page[84] = 0x40; // 64 spare bytes per page
        page[92] = 0x40; // 64 pages per block
        page[96] = 0x00;
        page[97] = 0x04; // 1024 blocks
        page[100] = 0x01;
        page[101] = 0x23;
        page[102] = 0x01;
        for (int i = 110; i < 254; i++)
            page[i] = (byte)((i * 37) ^ 0xA5);
        ushort crc = OnfiNand8Verifier.ComputeOnfiCrc16(page.AsSpan(0, 254));
        page[254] = (byte)(crc & 0xFF);
        page[255] = (byte)(crc >> 8);
        return page;
    }

    public void Evaluate(Func<string, bool> input)
    {
        bool ceLevel = input(ce);
        bool cleLevel = input(cle);
        bool aleLevel = input(ale);
        bool weLevel = input(we);
        bool reLevel = input(re);

        if (busy > 0)
            busy--;

        if (ceLevel)
        {
            ioOut = null;
        }
        else
        {
            if (weLevel && !prevWe)
            {
                byte value = 0;
                for (int i = 0; i < 8; i++)
                {
                    if (input(io[i]))
                        value |= (byte)(1 << i);
                }

                // Only CLE alone latches a command and only ALE alone latches an address; CLE and ALE together is illegal.
                if (cleLevel && !aleLevel)
                    OnCommand(value);
                else if (aleLevel && !cleLevel)
                    OnAddress(value);
            }

            if (reLevel && !prevRe && output is not null)
                outputPos++;

            ioOut = !reLevel && !cleLevel && !aleLevel && output is not null ? output[outputPos % output.Length] : null;
        }

        prevWe = weLevel;
        prevRe = reLevel;
    }

    private void OnCommand(byte value)
    {
        command = value;
        address.Clear();
        switch (value)
        {
            case 0xFF:
                busy = 8;
                output = [0xE0];
                outputPos = 0;
                break;
            case 0x70:
                output = [0xE0];
                outputPos = 0;
                break;
            case 0x90:
            case 0xEC:
                output = null;
                break;
        }
    }

    private void OnAddress(byte value)
    {
        address.Add(value);
        if (address.Count != 1)
            return;
        if (command == 0x90)
        {
            output = value switch
            {
                0x20 => [(byte)'O', (byte)'N', (byte)'F', (byte)'I'],
                0x00 => [0x2C, 0xF1, 0x80, 0x95],
                _ => [0xFF, 0xFF, 0xFF, 0xFF],
            };
            outputPos = 0;
        }
        else if (command == 0xEC)
        {
            output = value == 0x00 ? ParameterPage : [0xFF];
            outputPos = 0;
            busy = 8;
        }
    }

    public bool? Drive(string net)
    {
        if (net == rb)
            return busy > 0 ? false : null;
        for (int i = 0; i < 8; i++)
        {
            if (net == io[i])
                return ioOut is byte b ? ((b >> i) & 1) != 0 : null;
        }

        return null;
    }
}

/// <summary>I2C slave with a 256-byte register file: address match, ACK, register pointer write, sequential read.</summary>
internal sealed class VirtualI2cDevice(string sclNet, string sdaNet, byte address7) : IVirtualChip
{
    private enum Phase
    {
        Idle,
        Receiving,
        AckOut,
        Sending,
        AckIn,
    }

    private readonly byte[] memory = [.. Enumerable.Range(0, 256).Select(i => (byte)(i ^ 0x5A))];
    private Phase phase;
    private int bitCount;
    private int shift;
    private int sendBit;
    private byte sendByte;
    private int pointer;
    private bool gotAddress;
    private bool firstData = true;
    private bool isRead;
    private bool masterAck;
    private bool sdaLow;
    private bool prevScl = true;
    private bool prevSda = true;

    public void Evaluate(Func<string, bool> input)
    {
        bool scl = input(sclNet);
        bool sda = input(sdaNet);
        bool start = scl && prevScl && prevSda && !sda;
        bool stop = scl && prevScl && !prevSda && sda;

        if (start)
        {
            phase = Phase.Receiving;
            bitCount = 0;
            shift = 0;
            sdaLow = false;
            gotAddress = false;
            firstData = true;
            isRead = false;
        }
        else if (stop)
        {
            phase = Phase.Idle;
            sdaLow = false;
        }
        else
        {
            if (scl && !prevScl)
                OnRising(sda);
            if (!scl && prevScl)
                OnFalling();
        }

        prevScl = scl;
        prevSda = sda;
    }

    private void OnRising(bool sda)
    {
        if (phase == Phase.Receiving)
        {
            shift = (shift << 1) | (sda ? 1 : 0);
            bitCount++;
        }
        else if (phase == Phase.AckIn)
        {
            masterAck = !sda;
        }
    }

    private void OnFalling()
    {
        switch (phase)
        {
            case Phase.Receiving when bitCount == 8:
            {
                byte value = (byte)shift;
                bitCount = 0;
                shift = 0;
                if (!gotAddress)
                {
                    gotAddress = true;
                    if ((value >> 1) == address7)
                    {
                        isRead = (value & 1) != 0;
                        phase = Phase.AckOut;
                        sdaLow = true;
                    }
                    else
                    {
                        phase = Phase.Idle;
                    }
                }
                else
                {
                    if (firstData)
                    {
                        pointer = value;
                        firstData = false;
                    }
                    else
                    {
                        memory[pointer & 0xFF] = value;
                        pointer++;
                    }

                    phase = Phase.AckOut;
                    sdaLow = true;
                }

                break;
            }

            case Phase.AckOut:
                sdaLow = false;
                if (isRead)
                    BeginSending();
                else
                    phase = Phase.Receiving;
                break;

            case Phase.Sending:
                sendBit++;
                if (sendBit == 8)
                {
                    sdaLow = false;
                    phase = Phase.AckIn;
                }
                else
                {
                    sdaLow = ((sendByte >> (7 - sendBit)) & 1) == 0;
                }

                break;

            case Phase.AckIn:
                if (masterAck)
                {
                    pointer++;
                    BeginSending();
                }
                else
                {
                    phase = Phase.Idle;
                }

                break;
        }
    }

    private void BeginSending()
    {
        phase = Phase.Sending;
        sendByte = memory[pointer & 0xFF];
        sendBit = 0;
        sdaLow = (sendByte & 0x80) == 0;
    }

    public bool? Drive(string net) => net == sdaNet && sdaLow ? false : null;
}
