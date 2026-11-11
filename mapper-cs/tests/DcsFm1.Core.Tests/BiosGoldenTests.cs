using System.Security.Cryptography;
using System.Text.Json;
using DcsFm1.Core.DcsBios;
using Xunit;

namespace DcsFm1.Core.Tests;

/// <summary>Values produced by the Python reference (mapper-cs/tools/gen_golden_bios.py).</summary>
public class BiosGoldenTests
{
    private static readonly JsonElement G = JsonDocument.Parse(File.ReadAllText("golden_bios.json")).RootElement;
    private static byte[] H(string hex) => Convert.FromHexString(hex);

    [Fact]
    public void ExportDecoder_MatchesPythonOnEveryCase()
    {
        int n = 0;
        foreach (var c in G.GetProperty("export").EnumerateArray())
        {
            n++;
            var d = new ExportDecoder();
            foreach (var op in c.GetProperty("ops").EnumerateArray())
            {
                if (op.TryGetProperty("feed", out var f)) d.Feed(H(f.GetString()!));
                else if (op.TryGetProperty("feed_bytewise", out var fb)) foreach (byte b in H(fb.GetString()!)) d.Feed([b]);
                else if (op.TryGetProperty("reset", out _)) d.Reset();
            }
            var probes = c.GetProperty("probes").EnumerateArray().ToList();
            var values = c.GetProperty("values").EnumerateArray().ToList();
            for (int i = 0; i < probes.Count; i++)
            {
                var p = probes[i];
                var o = new OutputSpec(p.GetProperty("address").GetInt32(),
                                       p.TryGetProperty("mask", out var m) ? m.GetInt32() : 0xFFFF,
                                       p.TryGetProperty("shift", out var s) ? s.GetInt32() : 0,
                                       p.TryGetProperty("max", out var mx) ? mx.GetInt32() : 65535,
                                       p.GetProperty("type").GetString()!,
                                       p.TryGetProperty("length", out var l) ? l.GetInt32() : null);
                if (o.Type == "string") Assert.Equal(values[i].GetString(), d.ReadString(o));
                else Assert.Equal(values[i].GetInt32(), d.ReadInt(o));
            }
            Assert.Equal(c.GetProperty("frames").GetInt64(), d.Frames);
            Assert.Equal(c.GetProperty("dropped").GetInt64(), d.DroppedBytes);
            Assert.Equal(c.GetProperty("state_sha256").GetString(), Convert.ToHexString(SHA256.HashData(d.State)).ToLowerInvariant());
        }
        Assert.Equal(7, n);
    }

    [Fact]
    public void StateCache_IsStaleUntilFirstFrameAndAfterTimeout()
    {
        double now = 100;
        var d = new ExportDecoder { Clock = () => now };
        var cache = new StateCache(d, 1.0);
        var o = new OutputSpec(0, 0xFFFF, 0, 65535, "integer");
        Assert.Null(cache.Get(o));
        d.Feed([0x55, 0x55, 0x55, 0x55]);
        Assert.Equal(0, cache.Get(o));
        now = 105;
        Assert.Null(cache.Get(o));
    }

    private static Control Ctl(JsonElement inputs) => new()
    {
        Identifier = "KNOB", Category = "C", ControlType = "dial", Description = "d",
        Inputs = inputs.EnumerateArray().Select(i => new InputSpec(i.GetProperty("interface").GetString()!, "",
            i.TryGetProperty("max_value", out var m) ? m.GetInt32() : null,
            i.TryGetProperty("suggested_step", out var s) ? s.GetInt32() : null,
            i.TryGetProperty("argument", out var a) ? a.GetString() : null)).ToList(),
    };

    private static byte[]? Try(Control c, string iface, JsonElement arg)
    {
        try
        {
            return arg.ValueKind == JsonValueKind.Number ? CommandBuilder.Build(c, iface, arg.GetInt64())
                                                         : CommandBuilder.Build(c, iface, arg.GetString()!);
        }
        catch (CommandException) { return null; }
    }

    [Fact]
    public void CommandBuilder_MatchesPythonIncludingRefusals()
    {
        var cmds = G.GetProperty("commands");
        var knob = Ctl(cmds.GetProperty("inputs"));
        foreach (var c in cmds.GetProperty("cases").EnumerateArray())
        {
            var control = c.TryGetProperty("inputs", out var ins) ? Ctl(ins) : knob;
            var got = Try(control, c.GetProperty("iface").GetString()!, c.GetProperty("arg"));
            if (c.TryGetProperty("error", out _)) Assert.True(got is null, $"expected refusal: {c}");
            else Assert.Equal(c.GetProperty("result").GetString(), Convert.ToHexString(got ?? []).ToLowerInvariant());
        }
    }

    [Fact]
    public void TextSimilarity_EqualsDifflibRatio()
    {
        int n = 0;
        foreach (var c in G.GetProperty("ratio").EnumerateArray())
        {
            n++;
            Assert.Equal(c.GetProperty("ratio").GetDouble(), TextSim.Ratio(c.GetProperty("a").GetString()!, c.GetProperty("b").GetString()!), 12);
        }
        Assert.Equal(576, n);
    }

    private static Catalog Synthetic()
    {
        var c = new Catalog("T");
        foreach (var (id, desc, cat) in new[]
        {
            ("LEFT_DDI_BRT_CTL", "Brightness Control Knob", "Left DDI"), ("LEFT_DDI_CONT_CTL", "Contrast Control Knob", "Left DDI"),
            ("RIGHT_DDI_CONT_CTL", "Contrast Control Knob", "Right DDI"), ("AMPCD_CONT_CTL", "Contrast", "AMPCD"),
            ("FLIR_SW", "FLIR switch", "Sensors"),
        })
            c.Add(new Control { Identifier = id, Category = cat, ControlType = "t", Description = desc });
        return c;
    }

    private static void CheckSearch(Catalog cat, JsonElement cases)
    {
        foreach (var c in cases.EnumerateArray())
        {
            string q = c.GetProperty("q").GetString()!;
            var want = c.GetProperty("ids").EnumerateArray().Select(x => x.GetString()!).ToList();
            Assert.True(want.SequenceEqual(cat.Search(q).Select(x => x.Identifier)),
                        $"search '{q}': expected [{string.Join(",", want.Take(5))}]");
        }
    }

    [Fact]
    public void Search_Synthetic_MatchesPython() => CheckSearch(Synthetic(), G.GetProperty("synthetic_search"));

    [Fact]
    public void RealHornetCatalog_LoadsAndSearchesLikePython()
    {
        if (!G.TryGetProperty("hornet", out var h) || !File.Exists(Path.Combine(Catalog.JsonDir(), "FA-18C_hornet.json")))
            return;                                                // DCS-BIOS not installed here
        var cat = Catalog.LoadModule("FA-18C_hornet");
        Assert.Equal(h.GetProperty("count").GetInt32(), cat.Controls.Count);
        Assert.Equal(h.GetProperty("errors").GetInt32(), cat.Errors.Count);
        Assert.Equal(h.GetProperty("first_ids").EnumerateArray().Select(x => x.GetString()),
                     cat.Controls.Take(20).Select(x => x.Identifier));
        foreach (var p in h.GetProperty("picked").EnumerateArray())
        {
            var c = cat.ById[p.GetProperty("id").GetString()!];
            Assert.Equal(p.GetProperty("category").GetString(), c.Category);
            Assert.Equal(p.GetProperty("type").GetString(), c.ControlType);
            Assert.Equal(p.GetProperty("desc").GetString(), c.Description);
            var ins = p.GetProperty("inputs").EnumerateArray().ToList();
            Assert.Equal(ins.Count, c.Inputs.Count);
            for (int i = 0; i < ins.Count; i++)
            {
                Assert.Equal(ins[i][0].GetString(), c.Inputs[i].Interface);
                Assert.Equal(ins[i][2].ValueKind == JsonValueKind.Null ? null : ins[i][2].GetInt32(), c.Inputs[i].MaxValue);
                Assert.Equal(ins[i][4].ValueKind == JsonValueKind.Null ? null : ins[i][4].GetString(), c.Inputs[i].Argument);
            }
            var outs = p.GetProperty("outputs").EnumerateArray().ToList();
            Assert.Equal(outs.Count, c.Outputs.Count);
            for (int i = 0; i < outs.Count; i++)
            {
                Assert.Equal(outs[i][0].GetInt32(), c.Outputs[i].Address);
                Assert.Equal(outs[i][1].GetInt32(), c.Outputs[i].Mask);
                Assert.Equal(outs[i][2].GetInt32(), c.Outputs[i].ShiftBy);
                Assert.Equal(outs[i][3].GetInt32(), c.Outputs[i].MaxValue);
                Assert.Equal(outs[i][4].GetString(), c.Outputs[i].Type);
            }
        }
        CheckSearch(cat, h.GetProperty("search"));
    }

    [Fact]
    public void MissingCatalog_IsNotAnError()
    {
        Assert.Empty(Catalog.ListModules(@"Z:\nope"));
        var c = Catalog.LoadModule("X", @"Z:\nope");
        Assert.Empty(c.Controls);
        Assert.NotEmpty(c.Errors);
    }
}
