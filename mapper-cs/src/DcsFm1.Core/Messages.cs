using System.Buffers.Binary;
using System.Text;

namespace DcsFm1.Core;

public sealed class MessageException(string message) : Exception(message);

/// <summary>Message types, kinds and display constants. Port of dcsfm1/messages.py.</summary>
public static class Msg
{
    public const byte Hello = 0x01, HelloAck = 0x02, GetCaps = 0x03, Caps = 0x04, HelloReq = 0x05;
    public const byte InputEvent = 0x10;
    public const byte DisplayUpdate = 0x20, DisplayBulk = 0x21, Focus = 0x22;
    public const byte Heartbeat = 0x30, Status = 0x40, Ping = 0x50, Pong = 0x51, Goodbye = 0x60;

    public const byte KindButton = 0, KindEncoder = 1, KindPot = 2;
    public const byte WText = 0, WKnob = 1, WButton = 2;
    public const byte ModeClick = 0, ModeToggle = 1;
    public const int LabelMax = 16, ValueMax = 8, UnitMax = 4;
    /// <summary>Flags bit 2: a Macro mode screen (small widget, large name and action, longer value).</summary>
    public const byte FlagMacro = 4;

    /// <summary>ASCII only (every other character, non-BMP ones too, becomes one '?'); longer text is cut and ends with '~'.</summary>
    public static string Ellipsize(string s, int n)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes()) sb.Append(r.Value < 128 ? (char)r.Value : '?');
        string a = sb.ToString();
        return a.Length <= n ? a : a[..(n - 1)] + "~";
    }

    internal static void Need(ReadOnlySpan<byte> b, int n, string what)
    {
        if (b.Length < n) throw new MessageException($"{what}: need {n} bytes, got {b.Length}");
    }
}

public sealed record Hello(byte ProtoMajor, byte ProtoMinor, byte FwMajor, byte FwMinor, byte ModelId, byte HwRev,
                           byte InputCount, byte DisplayFlags, byte[] FlashUid)
{
    public byte[] Encode()
    {
        var o = new byte[16];
        o[0] = ProtoMajor; o[1] = ProtoMinor; o[2] = FwMajor; o[3] = FwMinor;
        o[4] = ModelId; o[5] = HwRev; o[6] = InputCount; o[7] = DisplayFlags;
        FlashUid.AsSpan(0, Math.Min(8, FlashUid.Length)).CopyTo(o.AsSpan(8));
        return o;
    }

    public static Hello Decode(ReadOnlySpan<byte> b)
    {
        Msg.Need(b, 16, "HELLO");
        return new Hello(b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7], b[8..16].ToArray());
    }

    public string UidHex => Convert.ToHexString(FlashUid).ToLowerInvariant();
}

public sealed record HelloAck(ushort SessionId, byte Result = 0, byte Reason = 0)
{
    public byte[] Encode()
    {
        var o = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(o, SessionId);
        o[2] = Result; o[3] = Reason;
        return o;
    }

    public static HelloAck Decode(ReadOnlySpan<byte> b)
    {
        Msg.Need(b, 4, "HELLO_ACK");
        return new HelloAck(BinaryPrimitives.ReadUInt16LittleEndian(b), b[2], b[3]);
    }
}

public sealed record Capabilities(IReadOnlyList<(byte Id, byte Kind)> Inputs, ushort Width = 240, ushort Height = 240)
{
    public byte[] Encode()
    {
        var o = new List<byte> { (byte)Inputs.Count };
        foreach (var (id, kind) in Inputs) { o.Add(id); o.Add(kind); }
        var wh = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(wh, Width);
        BinaryPrimitives.WriteUInt16LittleEndian(wh.AsSpan(2), Height);
        o.AddRange(wh);
        return o.ToArray();
    }

    public static Capabilities Decode(ReadOnlySpan<byte> b)
    {
        Msg.Need(b, 1, "CAPABILITIES");
        int n = b[0];
        Msg.Need(b, 1 + 2 * n + 4, "CAPABILITIES");
        var ins = new List<(byte, byte)>();
        for (int i = 0; i < n; i++) ins.Add((b[1 + 2 * i], b[2 + 2 * i]));
        return new Capabilities(ins, BinaryPrimitives.ReadUInt16LittleEndian(b[(1 + 2 * n)..]),
                                BinaryPrimitives.ReadUInt16LittleEndian(b[(3 + 2 * n)..]));
    }
}

/// <summary>value: button 1 press / 0 release / 2 long press; encoder signed delta; pot 0..127.</summary>
public sealed record InputEvent(byte InputId, byte Kind, sbyte Value, ushort Sequence)
{
    public byte[] Encode()
    {
        var o = new byte[5];
        o[0] = InputId; o[1] = Kind; o[2] = (byte)Value;
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(3), Sequence);
        return o;
    }

    public static InputEvent Decode(ReadOnlySpan<byte> b)
    {
        Msg.Need(b, 5, "INPUT_EVENT");
        return new InputEvent(b[0], b[1], (sbyte)b[2], BinaryPrimitives.ReadUInt16LittleEndian(b[3..]));
    }
}

public sealed record DisplayUpdate(byte Page, string Label, string Value, string Unit = "", byte Flags = 0,
                                   byte Widget = 0, byte Pos = 0, byte Mode = 0)
{
    public byte[] Encode()
    {
        var lab = Encoding.ASCII.GetBytes(Msg.Ellipsize(Label, Msg.LabelMax));
        var val = Encoding.ASCII.GetBytes(Msg.Ellipsize(Value, (Flags & Msg.FlagMacro) != 0 ? Msg.LabelMax : Msg.ValueMax));
        var uni = Encoding.ASCII.GetBytes(Msg.Ellipsize(Unit, Msg.UnitMax));
        var o = new List<byte> { Page, Flags, (byte)lab.Length };
        o.AddRange(lab); o.Add((byte)val.Length); o.AddRange(val); o.Add((byte)uni.Length); o.AddRange(uni);
        if (Widget != 0) { o.Add(Widget); o.Add(Pos); o.Add(Mode); }   // trailer only for the big widgets
        return o.ToArray();
    }

    public static DisplayUpdate Decode(ReadOnlySpan<byte> b)
    {
        Msg.Need(b, 3, "DISPLAY_UPDATE");
        byte page = b[0], flags = b[1];
        int i = 3;
        var parts = new string[3];
        for (int part = 0; part < 3; part++)
        {
            int n;
            if (part == 0) n = b[2];
            else { Msg.Need(b, i + 1, "DISPLAY_UPDATE"); n = b[i]; i++; }
            Msg.Need(b, i + n, "DISPLAY_UPDATE");
            parts[part] = Encoding.ASCII.GetString(b.Slice(i, n));
            i += n;
        }
        byte w = 0, p = 0, m = 0;
        if (b.Length >= i + 3) { w = b[i]; p = b[i + 1]; m = b[i + 2]; }
        return new DisplayUpdate(page, parts[0], parts[1], parts[2], flags, w, p, m);
    }
}

public sealed record Heartbeat(uint UptimeMs, ushort LastSeq)
{
    public byte[] Encode()
    {
        var o = new byte[6];
        BinaryPrimitives.WriteUInt32LittleEndian(o, UptimeMs);
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(4), LastSeq);
        return o;
    }

    public static Heartbeat Decode(ReadOnlySpan<byte> b)
    {
        Msg.Need(b, 6, "HEARTBEAT");
        return new Heartbeat(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt16LittleEndian(b[4..]));
    }
}

public sealed record Status(byte ErrorCode, ushort OverflowCount = 0)
{
    public byte[] Encode()
    {
        var o = new byte[3];
        o[0] = ErrorCode;
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(1), OverflowCount);
        return o;
    }

    public static Status Decode(ReadOnlySpan<byte> b)
    {
        Msg.Need(b, 3, "STATUS");
        return new Status(b[0], BinaryPrimitives.ReadUInt16LittleEndian(b[1..]));
    }
}
