using System.Text.Json;
using DcsFm1.Core;
using Xunit;

namespace DcsFm1.Core.Tests;

/// <summary>Every value below was produced by the Python reference (mapper-cs/tools/gen_golden.py).</summary>
public class GoldenTests
{
    private static readonly JsonElement G = JsonDocument.Parse(File.ReadAllText("golden.json")).RootElement;
    private static byte[] H(string hex) => Convert.FromHexString(hex);
    private static string X(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    [Fact]
    public void Crc8_MatchesPython()
    {
        foreach (var c in G.GetProperty("crc8").EnumerateArray())
            Assert.Equal((byte)c.GetProperty("out").GetInt32(), Protocol.Crc8(H(c.GetProperty("in").GetString()!)));
        Assert.Equal(0xF4, Protocol.Crc8("123456789"u8));
    }

    [Fact]
    public void Pack7_MatchesPythonAndRoundTrips()
    {
        foreach (var c in G.GetProperty("pack7").EnumerateArray())
        {
            var raw = H(c.GetProperty("raw").GetString()!);
            var packed = Protocol.Pack7(raw);
            Assert.Equal(c.GetProperty("packed").GetString(), X(packed));
            Assert.All(packed, b => Assert.True(b < 0x80));
            Assert.Equal(raw, Protocol.Unpack7(packed));
        }
    }

    [Fact]
    public void Frames_EncodeByteForByteAndDecodeBack()
    {
        foreach (var c in G.GetProperty("frames").EnumerateArray())
        {
            byte type = (byte)c.GetProperty("type").GetInt32();
            var payload = H(c.GetProperty("payload").GetString()!);
            var frame = Protocol.Encode(type, payload);
            Assert.Equal(c.GetProperty("frame").GetString(), X(frame));
            var (t, p) = Protocol.Decode(frame);
            Assert.Equal(type, t);
            Assert.Equal(payload, p);
        }
    }

    [Fact]
    public void BadFrames_AreRejectedWithTheSameKind()
    {
        foreach (var c in G.GetProperty("bad_frames").EnumerateArray())
        {
            var e = Assert.Throws<FrameException>(() => Protocol.Decode(H(c.GetProperty("frame").GetString()!)));
            Assert.Equal(c.GetProperty("kind").GetString() == "crc", e.IsCrc);
        }
        Assert.Throws<FrameException>(() => Protocol.Encode(0x80, []));
        Assert.Throws<FrameException>(() => Protocol.Encode(0x10, new byte[Protocol.MaxPayload + 1]));
    }

    [Fact]
    public void Parser_ResyncsAndCountsLikePython()
    {
        var c = G.GetProperty("parser");
        var parser = new FrameParser();
        var got = parser.Feed(H(c.GetProperty("stream").GetString()!));
        var want = c.GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal(want.Count, got.Count);
        for (int i = 0; i < want.Count; i++)
        {
            Assert.Equal((byte)want[i].GetProperty("type").GetInt32(), got[i].Type);
            Assert.Equal(want[i].GetProperty("payload").GetString(), X(got[i].Payload));
        }
        Assert.Equal(c.GetProperty("crc_errors").GetInt32(), parser.CrcErrors);
        Assert.Equal(c.GetProperty("bad_frames").GetInt32(), parser.BadFrames);
    }

    [Fact]
    public void Parser_WorksOneByteAtATime()
    {
        var parser = new FrameParser();
        var frame = Protocol.Encode(Msg.Ping, [9, 8, 7, 6]);
        var got = new List<(byte, byte[])>();
        foreach (byte b in frame) got.AddRange(parser.Feed([b]));
        Assert.Single(got);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, got[0].Item2);
    }

    [Fact]
    public void MessageTypeConstants_MatchPython()
    {
        var t = G.GetProperty("types");
        Assert.Equal(Msg.Hello, t.GetProperty("T_HELLO").GetInt32());
        Assert.Equal(Msg.Focus, t.GetProperty("T_FOCUS").GetInt32());
        Assert.Equal(Msg.Pong, t.GetProperty("T_PONG").GetInt32());
        Assert.Equal(Msg.HelloReq, t.GetProperty("T_HELLO_REQ").GetInt32());
        Assert.Equal(Msg.Goodbye, t.GetProperty("T_GOODBYE").GetInt32());
    }

    [Fact]
    public void Messages_EncodeLikePython_AndDecodeBack()
    {
        foreach (var c in G.GetProperty("messages").EnumerateArray())
        {
            var a = c.GetProperty("args");
            string want = c.GetProperty("hex").GetString()!;
            switch (c.GetProperty("kind").GetString())
            {
                case "input_event":
                {
                    var m = new InputEvent((byte)a[0].GetInt32(), (byte)a[1].GetInt32(), (sbyte)a[2].GetInt32(), (ushort)a[3].GetInt32());
                    Assert.Equal(want, X(m.Encode()));
                    Assert.Equal(m, InputEvent.Decode(H(want)));
                    break;
                }
                case "display_update":
                {
                    var m = new DisplayUpdate((byte)a[0].GetInt32(), a[1].GetString()!, a[2].GetString()!, a[3].GetString()!,
                                              (byte)a[4].GetInt32(), (byte)a[5].GetInt32(), (byte)a[6].GetInt32(), (byte)a[7].GetInt32());
                    Assert.Equal(want, X(m.Encode()));
                    var d = DisplayUpdate.Decode(H(want));
                    Assert.Equal(m.Widget, d.Widget);
                    Assert.Equal(m.Pos, d.Pos);
                    Assert.Equal(m.Page, d.Page);
                    break;
                }
                case "hello":
                {
                    var m = new Hello((byte)a[0].GetInt32(), (byte)a[1].GetInt32(), (byte)a[2].GetInt32(), (byte)a[3].GetInt32(),
                                      (byte)a[4].GetInt32(), (byte)a[5].GetInt32(), (byte)a[6].GetInt32(), (byte)a[7].GetInt32(), H(a[8].GetString()!));
                    Assert.Equal(want, X(m.Encode()));
                    Assert.Equal(m.UidHex, Hello.Decode(H(want)).UidHex);
                    break;
                }
                case "hello_ack":
                    Assert.Equal(want, X(new HelloAck((ushort)a[0].GetInt32(), (byte)a[1].GetInt32(), (byte)a[2].GetInt32()).Encode()));
                    break;
                case "capabilities":
                {
                    var ins = a[0].EnumerateArray().Select(x => ((byte)x[0].GetInt32(), (byte)x[1].GetInt32())).ToList();
                    var m = new Capabilities(ins, (ushort)a[1].GetInt32(), (ushort)a[2].GetInt32());
                    Assert.Equal(want, X(m.Encode()));
                    Assert.Equal(ins, Capabilities.Decode(H(want)).Inputs.ToList());
                    break;
                }
                case "heartbeat":
                    Assert.Equal(want, X(new Heartbeat((uint)a[0].GetInt64(), (ushort)a[1].GetInt32()).Encode()));
                    break;
                case "status":
                    Assert.Equal(want, X(new Status((byte)a[0].GetInt32(), (ushort)a[1].GetInt32()).Encode()));
                    break;
                default:
                    Assert.Fail("unknown golden kind");
                    break;
            }
        }
    }

    [Fact]
    public void ShortPayloads_AreRejected()
    {
        Assert.Throws<MessageException>(() => InputEvent.Decode([1, 2]));
        Assert.Throws<MessageException>(() => DisplayUpdate.Decode([0, 0, 5, 65, 66]));
        Assert.Throws<MessageException>(() => Hello.Decode(new byte[8]));
    }
}
