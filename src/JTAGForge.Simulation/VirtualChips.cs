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

    /// <summary>Called when CS# rises at the end of a non-empty SPI transaction (for Page Program / Load commits).</summary>
    protected virtual void OnTransactionComplete(IReadOnlyList<byte> bytes) { }

    public void Evaluate(Func<string, bool> input)
    {
        bool cs = input(csNet);
        bool sck = input(sckNet);
        bool mosi = input(mosiNet);

        if (cs)
        {
            if (!prevCs && received.Count > 0)
                OnTransactionComplete(received);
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

/// <summary>Winbond W25Q32-like JEDEC SPI NOR (EF 40 16) with JESD216 SFDP and 16 KiB writable NOR memory.</summary>
internal sealed class VirtualSpiNorChip : VirtualSpiSlave
{
    private static readonly byte[] Sfdp = BuildSfdp();
    private readonly byte[] memory = new byte[16 * 1024];
    private bool wel;
    private int wip;

    public VirtualSpiNorChip(string cs, string sck, string mosi, string miso)
        : base(cs, sck, mosi, miso)
    {
        Array.Fill(memory, (byte)0xFF);
    }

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
            {
                byte status = (byte)((wel ? 0x02 : 0x00) | (wip > 0 ? 0x01 : 0x00));
                if (wip > 0) wip--;
                return (SpiAction.Respond, [status]);
            }

            case 0x06:
                wel = true;
                return (SpiAction.Ignore, []);
            case 0x04:
                wel = false;
                return (SpiAction.Ignore, []);
            case 0x03:
                if (bytes.Count < 4)
                    return (SpiAction.NeedMore, []);
                int readAddr = (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
                byte[] readBuf = new byte[memory.Length];
                for (int i = 0; i < readBuf.Length; i++)
                    readBuf[i] = memory[(readAddr + i) % memory.Length];
                return (SpiAction.Respond, readBuf);
            case 0x20:
                if (bytes.Count < 4)
                    return (SpiAction.NeedMore, []);
                if (wel)
                {
                    int secAddr = (((bytes[1] << 16) | (bytes[2] << 8) | bytes[3]) & ~0xFFF) % memory.Length;
                    Array.Fill(memory, (byte)0xFF, secAddr, Math.Min(4096, memory.Length - secAddr));
                    wel = false;
                    wip = 2;
                }

                return (SpiAction.Ignore, []);
            case 0x02:
                return (SpiAction.NeedMore, []);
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

    protected override void OnTransactionComplete(IReadOnlyList<byte> bytes)
    {
        if (bytes.Count >= 5 && bytes[0] == 0x02 && wel)
        {
            int addr = (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
            int pageBase = addr & ~0xFF;
            int col = addr & 0xFF;
            for (int i = 4; i < bytes.Count; i++)
            {
                int target = (pageBase + ((col + (i - 4)) & 0xFF)) % memory.Length;
                memory[target] &= bytes[i];
            }

            wel = false;
            wip = 1;
        }
    }
}

/// <summary>Winbond W25N-like SPI NAND (EF AA 21): Reset, Read ID, Get Feature, Block Erase, Page Program, and Page Read.</summary>
internal sealed class VirtualSpiNandChip : VirtualSpiSlave
{
    private const int PageSize = 2048;
    private const int PageCount = 4;
    private readonly byte[] pages = new byte[PageSize * PageCount];
    private readonly byte[] cache = new byte[PageSize];
    private bool wel;
    private int oip;

    public VirtualSpiNandChip(string cs, string sck, string mosi, string miso)
        : base(cs, sck, mosi, miso)
    {
        Array.Fill(pages, (byte)0xFF);
        Array.Fill(cache, (byte)0xFF);
    }

    protected override (SpiAction Action, byte[] Response) OnByte(IReadOnlyList<byte> bytes)
    {
        switch (bytes[0])
        {
            case 0x9F:
                return bytes.Count < 2 ? (SpiAction.NeedMore, []) : (SpiAction.Respond, [0xEF, 0xAA, 0x21]);
            case 0x0F:
                if (bytes.Count < 2)
                    return (SpiAction.NeedMore, []);
                byte sr = (byte)((wel ? 0x02 : 0x00) | (oip > 0 ? 0x01 : 0x00));
                if (oip > 0) oip--;
                return (SpiAction.Respond, [sr]);
            case 0x06:
                wel = true;
                return (SpiAction.Ignore, []);
            case 0x04:
                wel = false;
                return (SpiAction.Ignore, []);
            case 0xD8:
                if (bytes.Count < 4)
                    return (SpiAction.NeedMore, []);
                if (wel)
                {
                    Array.Fill(pages, (byte)0xFF);
                    wel = false;
                    oip = 1;
                }

                return (SpiAction.Ignore, []);
            case 0x02:
                return (SpiAction.NeedMore, []);
            case 0x10:
                if (bytes.Count < 4)
                    return (SpiAction.NeedMore, []);
                if (wel)
                {
                    int page = ((bytes[1] << 16) | (bytes[2] << 8) | bytes[3]) % PageCount;
                    int pageBase = page * PageSize;
                    for (int i = 0; i < PageSize; i++)
                        pages[pageBase + i] &= cache[i];
                    wel = false;
                    oip = 1;
                }

                return (SpiAction.Ignore, []);
            case 0x13:
                if (bytes.Count < 4)
                    return (SpiAction.NeedMore, []);
                int rPage = ((bytes[1] << 16) | (bytes[2] << 8) | bytes[3]) % PageCount;
                Array.Copy(pages, rPage * PageSize, cache, 0, PageSize);
                oip = 1;
                return (SpiAction.Ignore, []);
            case 0x03:
                if (bytes.Count < 4)
                    return (SpiAction.NeedMore, []);
                int col = ((bytes[1] << 8) | bytes[2]) % PageSize;
                byte[] slice = new byte[PageSize - col];
                Array.Copy(cache, col, slice, 0, slice.Length);
                return (SpiAction.Respond, slice);
            default:
                return (SpiAction.Ignore, []);
        }
    }

    protected override void OnTransactionComplete(IReadOnlyList<byte> bytes)
    {
        if (bytes.Count >= 4 && bytes[0] == 0x02)
        {
            int col = ((bytes[1] << 8) | bytes[2]) % PageSize;
            Array.Fill(cache, (byte)0xFF);
            for (int i = 3; i < bytes.Count && col + (i - 3) < PageSize; i++)
                cache[col + (i - 3)] = bytes[i];
        }
    }
}

/// <summary>
/// TI ADC12S101 behavioral model (12-bit 3-wire SPI Mode 3 SAR ADC):
/// on falling CS# latches 4 leading zeros + 12-bit sample code; shifts MSB-first onto SDATA on each falling SCLK.
/// </summary>
internal sealed class VirtualAdc12S101Chip(string csNet, string sclkNet, string sdataNet, ushort sampleCode = 0x0A5C) : IVirtualChip
{
    private readonly ushort frame = (ushort)(sampleCode & 0x0FFF);
    private int bitIndex = -1;
    private bool sdata;
    private bool driven;
    private bool prevCs = true;
    private bool prevSclk = true;

    public void Evaluate(Func<string, bool> input)
    {
        bool cs = input(csNet);
        bool sclk = input(sclkNet);

        if (cs)
        {
            bitIndex = -1;
            driven = false;
            prevCs = true;
            prevSclk = sclk;
            return;
        }

        if (prevCs)
        {
            bitIndex = 0;
            driven = false;
        }

        bool fallingSclk = !sclk && prevSclk;
        if (fallingSclk && bitIndex >= 0 && bitIndex < 16)
        {
            sdata = ((frame >> (15 - bitIndex)) & 1) != 0;
            driven = true;
            bitIndex++;
        }

        prevCs = false;
        prevSclk = sclk;
    }

    public bool? Drive(string net) => net == sdataNet && driven ? sdata : null;
}

/// <summary>Micron-like 8-bit asynchronous ONFI NAND: Reset, Read ID (0x20 = "ONFI", 0x00 = ID), Status, Parameter Page.</summary>
internal sealed class VirtualOnfiNand8Chip : IVirtualChip
{
    private const int PageBytes = 2048 + 64;
    private const int DataBytes = 2048;
    private const int PagesPerBlock = 64;
    private const int BlockCount = 1024;

    /// <summary>A block that leaves the factory marked bad: its marker reads 0x00 and erase/program report failure.</summary>
    internal const int FactoryBadBlock = BlockCount - 1;

    private readonly Dictionary<int, byte[]> array = new() { [FactoryBadBlock * PagesPerBlock] = BadMarkerPage() };
    private byte[] pageRegister = Blank();
    private bool failed;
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
    private int writePos;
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

    private static byte[] Blank()
    {
        byte[] page = new byte[PageBytes];
        Array.Fill(page, (byte)0xFF);
        return page;
    }

    private static byte[] BadMarkerPage()
    {
        byte[] page = Blank();
        page[DataBytes] = 0x00;
        return page;
    }

    private int Column => address.Count >= 2 ? address[0] | (address[1] << 8) : 0;

    private int Row(int firstCycle) =>
        address.Count >= firstCycle + 3
            ? (address[firstCycle] | (address[firstCycle + 1] << 8) | (address[firstCycle + 2] << 16)) % (BlockCount * PagesPerBlock)
            : -1;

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
        page[110] = 0x04; // programs per page
        page[112] = 0x01; // ECC bits required
        for (int i = 113; i < 254; i++)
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
                else if (!cleLevel && !aleLevel)
                    OnData(value);
            }

            if (reLevel && !prevRe && output is not null)
                outputPos++;

            ioOut = !reLevel && !cleLevel && !aleLevel && output is not null ? output[outputPos % output.Length] : null;
        }

        prevWe = weLevel;
        prevRe = reLevel;
    }

    private void OnData(byte value)
    {
        if (command != 0x80 || address.Count < 5)
            return;
        if (writePos < PageBytes)
            pageRegister[writePos++] = value;
    }

    private void OnCommand(byte value)
    {
        byte previous = command;
        command = value;
        switch (value)
        {
            case 0x30 when previous == 0x00 && Row(2) is >= 0 and int readRow:
            {
                byte[] page = array.TryGetValue(readRow, out byte[]? stored) ? stored : Blank();
                output = Column < PageBytes ? page[Column..] : [0xFF];
                outputPos = 0;
                busy = 8;
                break;
            }

            case 0xD0 when previous == 0x60 && Row(0) is >= 0 and int eraseRow:
            {
                int block = eraseRow / PagesPerBlock;
                failed = block == FactoryBadBlock;
                for (int p = 0; !failed && p < PagesPerBlock; p++)
                    array.Remove((block * PagesPerBlock) + p);
                busy = 12;
                break;
            }

            case 0x10 when previous == 0x80 && Row(2) is >= 0 and int programRow:
            {
                failed = programRow / PagesPerBlock == FactoryBadBlock;
                if (!failed)
                {
                    // Programming can only clear bits; setting them needs an erase.
                    byte[] page = array.TryGetValue(programRow, out byte[]? stored) ? stored : Blank();
                    for (int i = 0; i < PageBytes; i++)
                        page[i] &= pageRegister[i];
                    array[programRow] = page;
                }

                busy = 8;
                break;
            }
        }

        address.Clear();
        switch (value)
        {
            case 0x00:
            case 0x60:
                output = null;
                break;
            case 0x80:
                output = null;
                pageRegister = Blank();
                writePos = 0;
                break;
            case 0xFF:
                busy = 8;
                output = [0xE0];
                outputPos = 0;
                break;
            case 0x70:
                output = [(byte)((busy > 0 ? 0x80 : 0xE0) | (failed ? 0x01 : 0x00))];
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
        if (command == 0x80 && address.Count == 2)
            writePos = Column;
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
