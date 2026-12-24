using JTAGForge.Tap;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Buses;

/// <summary>
/// I2C master over open-drain boundary-scan pins: a released line is Hi-Z (the board pull-up raises it), a low line is driven.
/// Each probe or transfer is one transport batch.
/// <satisfies id="JF-BUS-001"/>
/// </summary>
public sealed class BsdlI2cBus : II2cBus
{
    private const int MaxBytes = 4096;

    private readonly BusFrames frames;
    private readonly I2cPinMap pins;

    private BsdlI2cBus(BusFrames frames, I2cPinMap pins)
    {
        this.frames = frames;
        this.pins = pins;
    }

    /// <summary>Creates a bus after checking that SCL and SDA exist on the scanned device.</summary>
    public static Result<BsdlI2cBus, JtagError> Create(
        JtagChainSession session, IReadOnlyList<ChainTap> chain, int tapIndex, I2cPinMap pins, PinSafetyPolicy policy,
        IReadOnlyDictionary<string, bool>? holds = null)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (!BusFrames.Create(session, chain, tapIndex, policy, holds).TryGetValue(out BusFrames? f, out JtagError? error))
            return error;
        if (f.RequirePins(pins.Scl, pins.Sda).TryGetError(out JtagError? pinError))
            return pinError;
        return new BsdlI2cBus(f, pins);
    }

    /// <summary>Accumulates frames; a sample index marks the frame whose SDA reading matters.</summary>
    private sealed class Script(BsdlI2cBus bus)
    {
        public List<byte[]> Frames { get; } = [];
        public JtagError? Error { get; private set; }

        public int Line(bool scl, bool sda)
        {
            if (Error is not null)
                return -1;
            Result<byte[], JtagError> frame = bus.frames.Frame(
                (bus.pins.Scl, scl ? PinLevel.HiZ : PinLevel.Low), (bus.pins.Sda, sda ? PinLevel.HiZ : PinLevel.Low));
            if (!frame.TryGetValue(out byte[]? f, out JtagError? error))
            {
                Error = error;
                return -1;
            }

            Frames.Add(f);
            return Frames.Count - 1;
        }

        public void Start()
        {
            Line(true, true);
            Line(true, false);
            Line(false, false);
        }

        public void RepeatedStart()
        {
            Line(false, true);
            Line(true, true);
            Line(true, false);
            Line(false, false);
        }

        public void Stop()
        {
            Line(false, false);
            Line(true, false);
            Line(true, true);
        }

        /// <summary>Writes a byte MSB first and returns the frame index where the slave's ACK (SDA low) is sampled.</summary>
        public int WriteByte(byte value)
        {
            for (int bit = 7; bit >= 0; bit--)
            {
                bool b = ((value >> bit) & 1) != 0;
                Line(false, b);
                Line(true, b);
                Line(false, b);
            }

            Line(false, true);
            int ack = Line(true, true);
            Line(false, true);
            return ack;
        }

        /// <summary>Reads a byte (SDA released) and returns the 8 frame indices where each bit is sampled, then sends ACK or NACK.</summary>
        public int[] ReadByte(bool ack)
        {
            var samples = new int[8];
            for (int bit = 0; bit < 8; bit++)
            {
                Line(false, true);
                samples[bit] = Line(true, true);
                Line(false, true);
            }

            if (ack)
            {
                Line(false, false);
                Line(true, false);
                Line(false, true);
            }
            else
            {
                Line(false, true);
                Line(true, true);
                Line(false, true);
            }

            return samples;
        }
    }

    private bool Level(BsrSnapshot snapshot, string pin, out JtagError? error)
    {
        if (snapshot.ReadPin(pin).TryGetValue(out bool level, out JtagError? readError))
        {
            error = null;
            return level;
        }

        error = readError;
        return false;
    }

    /// <inheritdoc />
    public async ValueTask<Result<I2cIdleState, JtagError>> SampleBusIdleAsync(CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.i2c.idle");
        var s = new Script(this);
        s.Line(true, true);
        if (s.Error is not null)
            return s.Error;
        if (!(await frames.RunAsync(s.Frames, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;

        bool scl = Level(snapshots[0], pins.Scl, out JtagError? e1);
        bool sda = Level(snapshots[0], pins.Sda, out JtagError? e2);
        if (e1 is not null)
            return e1;
        if (e2 is not null)
            return e2;
        return new I2cIdleState(scl, sda);
    }

    /// <inheritdoc />
    public async ValueTask<Result<bool, JtagError>> ProbeAddressAsync(byte address7, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.i2c.probe");
        if (address7 > 0x7F)
            return new JtagError.Validation("address", "An I2C address is 7 bits (0x00 to 0x7F).");
        var s = new Script(this);
        s.Start();
        int ack = s.WriteByte((byte)(address7 << 1));
        s.Stop();
        if (s.Error is not null)
            return s.Error;
        if (!(await frames.RunAsync(s.Frames, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;

        bool sda = Level(snapshots[ack], pins.Sda, out JtagError? readError);
        if (readError is not null)
            return readError;
        return !sda; // SDA pulled low during the ninth clock is an ACK
    }

    /// <inheritdoc />
    public async ValueTask<Result<byte[], JtagError>> WriteReadAsync(
        byte address7, ReadOnlyMemory<byte> tx, int rxLength, CancellationToken cancellationToken)
    {
        using var stage = Log.Stage("bus.i2c.xfer");
        if (address7 > 0x7F)
            return new JtagError.Validation("address", "An I2C address is 7 bits (0x00 to 0x7F).");
        if (rxLength < 0 || tx.Length + rxLength == 0 || tx.Length > MaxBytes || rxLength > MaxBytes)
            return new JtagError.Validation("length", $"Transfer 1 to {MaxBytes} bytes each way.");

        var s = new Script(this);
        var acks = new List<(int Frame, string What)>();
        s.Start();
        if (tx.Length > 0)
        {
            acks.Add((s.WriteByte((byte)(address7 << 1)), "write address"));
            for (int i = 0; i < tx.Length; i++)
                acks.Add((s.WriteByte(tx.Span[i]), $"write byte {i}"));
        }

        var reads = new List<int[]>();
        if (rxLength > 0)
        {
            if (tx.Length > 0)
                s.RepeatedStart();
            acks.Add((s.WriteByte((byte)((address7 << 1) | 1)), "read address"));
            for (int i = 0; i < rxLength; i++)
                reads.Add(s.ReadByte(ack: i < rxLength - 1));
        }

        s.Stop();
        if (s.Error is not null)
            return s.Error;
        if (!(await frames.RunAsync(s.Frames, cancellationToken).ConfigureAwait(false)).TryGetValue(out IReadOnlyList<BsrSnapshot>? snapshots, out JtagError? error))
            return error;

        foreach ((int frame, string what) in acks)
        {
            bool sda = Level(snapshots[frame], pins.Sda, out JtagError? readError);
            if (readError is not null)
                return readError;
            if (sda)
                return new JtagError.DeviceMismatch("ACK", "NACK", $"I2C device 0x{address7:X2} did not acknowledge ({what}).");
        }

        byte[] data = new byte[rxLength];
        for (int i = 0; i < reads.Count; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                bool level = Level(snapshots[reads[i][bit]], pins.Sda, out JtagError? readError);
                if (readError is not null)
                    return readError;
                if (level)
                    data[i] |= (byte)(1 << (7 - bit));
            }
        }

        return data;
    }
}
