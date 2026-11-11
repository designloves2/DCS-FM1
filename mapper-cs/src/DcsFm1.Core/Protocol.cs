namespace DcsFm1.Core;

/// <summary>A frame could not be decoded. <see cref="IsCrc"/> separates a checksum mismatch from other defects.</summary>
public sealed class FrameException : Exception
{
    public bool IsCrc { get; }
    public FrameException(string message, bool isCrc = false) : base(message) => IsCrc = isCrc;
}

/// <summary>
/// Firmware to Mapper SysEx frame codec (spec 7.1, ADR-012). Port of dcsfm1/protocol.py.
/// <code>F0 7D 44 43 53 type len_lo7 len_hi7 packed(payload + crc8) F7</code>
/// Every byte between F0 and F7 is 7-bit clean.
/// </summary>
public static class Protocol
{
    public const int MaxPayload = 512;
    public const byte Eox = 0xF7;
    private static readonly byte[] Header = [0xF0, 0x7D, 0x44, 0x43, 0x53];

    /// <summary>CRC-8, polynomial 0x07, init 0, no reflection (CRC-8/SMBUS).</summary>
    public static byte Crc8(ReadOnlySpan<byte> data)
    {
        int crc = 0;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x80) != 0 ? ((crc << 1) ^ 0x07) & 0xFF : (crc << 1) & 0xFF;
        }
        return (byte)crc;
    }

    /// <summary>Per group of up to 7 bytes: one MSB byte (bit i = bit 7 of byte i), then the low 7 bits.</summary>
    public static byte[] Pack7(ReadOnlySpan<byte> raw)
    {
        var o = new List<byte>(PackedLen(raw.Length));
        for (int i = 0; i < raw.Length; i += 7)
        {
            int g = Math.Min(7, raw.Length - i);
            int msb = 0;
            for (int j = 0; j < g; j++) msb |= (raw[i + j] >> 7) << j;
            o.Add((byte)msb);
            for (int j = 0; j < g; j++) o.Add((byte)(raw[i + j] & 0x7F));
        }
        return o.ToArray();
    }

    public static int PackedLen(int n) => n + (n + 6) / 7;

    public static byte[] Unpack7(ReadOnlySpan<byte> packed)
    {
        var o = new List<byte>(packed.Length);
        int i = 0;
        while (i < packed.Length)
        {
            int msb = packed[i];
            int g = Math.Min(7, packed.Length - i - 1);
            if (g <= 0) throw new FrameException("dangling MSB byte");
            for (int j = 0; j < g; j++) o.Add((byte)(packed[i + 1 + j] | (((msb >> j) & 1) << 7)));
            i += 1 + g;
        }
        return o.ToArray();
    }

    public static byte[] Encode(byte type, ReadOnlySpan<byte> payload)
    {
        if (type >= 0x80) throw new FrameException("type must be 7-bit");
        int n = payload.Length;
        if (n > MaxPayload) throw new FrameException($"payload {n} > {MaxPayload}");
        byte lo = (byte)(n & 0x7F), hi = (byte)(n >> 7);
        var crcInput = new byte[3 + n];
        crcInput[0] = type; crcInput[1] = lo; crcInput[2] = hi;
        payload.CopyTo(crcInput.AsSpan(3));
        byte crc = Crc8(crcInput);
        var body = new byte[n + 1];
        payload.CopyTo(body);
        body[n] = crc;
        var packed = Pack7(body);
        var frame = new byte[Header.Length + 3 + packed.Length + 1];
        Header.CopyTo(frame, 0);
        frame[5] = type; frame[6] = lo; frame[7] = hi;
        packed.CopyTo(frame, 8);
        frame[^1] = Eox;
        return frame;
    }

    /// <summary>Decode one complete frame; throws <see cref="FrameException"/> on any defect.</summary>
    public static (byte Type, byte[] Payload) Decode(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < Header.Length + 4 || !frame[..5].SequenceEqual(Header) || frame[^1] != Eox)
            throw new FrameException("bad header/terminator");
        for (int i = 1; i < frame.Length - 1; i++)
            if ((frame[i] & 0x80) != 0) throw new FrameException("non-7-bit byte inside frame");
        byte type = frame[5], lo = frame[6], hi = frame[7];
        int n = lo | (hi << 7);
        if (n > MaxPayload) throw new FrameException("length too large");
        var body = frame[8..^1];
        if (body.Length != PackedLen(n + 1)) throw new FrameException("length mismatch");
        var raw = Unpack7(body);
        var payload = raw[..^1];
        byte crc = raw[^1];
        var crcInput = new byte[3 + payload.Length];
        crcInput[0] = type; crcInput[1] = lo; crcInput[2] = hi;
        payload.CopyTo(crcInput, 3);
        if (Crc8(crcInput) != crc) throw new FrameException("crc mismatch", isCrc: true);
        return (type, payload);
    }
}

/// <summary>Stream parser: feed SysEx bytes, get the valid frames. Bad frames are dropped and counted (spec 7.2).</summary>
public sealed class FrameParser
{
    private readonly List<byte> _buf = [];
    private static readonly int MaxFrame = 8 + Protocol.PackedLen(Protocol.MaxPayload + 1) + 1;
    public int CrcErrors { get; private set; }
    public int BadFrames { get; private set; }

    public List<(byte Type, byte[] Payload)> Feed(ReadOnlySpan<byte> data)
    {
        var result = new List<(byte, byte[])>();
        foreach (byte b in data)
        {
            if (b == 0xF0)
            {
                if (_buf.Count > 0) BadFrames++;
                _buf.Clear();
                _buf.Add(b);
            }
            else if (_buf.Count == 0)
            {
                continue;
            }
            else
            {
                _buf.Add(b);
                if (b == Protocol.Eox)
                {
                    var frame = _buf.ToArray();
                    _buf.Clear();
                    try { result.Add(Protocol.Decode(frame)); }
                    catch (FrameException e) { if (e.IsCrc) CrcErrors++; else BadFrames++; }
                }
                else if (_buf.Count > MaxFrame)
                {
                    _buf.Clear();
                    BadFrames++;
                }
            }
        }
        return result;
    }
}
