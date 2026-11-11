using System.Text.Json;
using System.Text.Json.Nodes;
using DcsFm1.Core;
using DcsFm1.Core.DcsBios;
using Xunit;

namespace DcsFm1.Core.Tests;

/// <summary>Replays scenarios recorded from the Python engine (mapper-cs/tools/gen_golden_engine.py).</summary>
public class EngineGoldenTests
{
    private static readonly JsonElement G = JsonDocument.Parse(File.ReadAllText("golden_engine.json")).RootElement;
    private static string X(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private static int? OptInt(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static Catalog BuildCatalog()
    {
        var cat = new Catalog("T");
        foreach (var c in G.GetProperty("catalog").EnumerateArray())
        {
            string id = c.GetProperty("id").GetString()!;
            var ctrl = new Control { Identifier = id, Category = "cat", ControlType = "t", Description = "desc " + id.ToLowerInvariant() };
            foreach (var i in c.GetProperty("inputs").EnumerateArray())
                ctrl.Inputs.Add(new InputSpec(i.GetProperty("interface").GetString()!, "", OptInt(i, "max_value"), OptInt(i, "suggested_step"),
                                              i.TryGetProperty("argument", out var a) ? a.GetString() : null));
            foreach (var o in c.GetProperty("outputs").EnumerateArray())
                ctrl.Outputs.Add(new OutputSpec(o.GetProperty("address").GetInt32(), o.GetProperty("mask").GetInt32(), o.GetProperty("shift_by").GetInt32(),
                                                o.GetProperty("max_value").GetInt32(), o.GetProperty("type").GetString()!, OptInt(o, "max_length")));
            cat.Add(ctrl);
        }
        return cat;
    }

    private sealed class Sim
    {
        public double T;
        public readonly ExportDecoder Dec;
        public readonly MappingEngine Eng;
        public List<string> Sent = [];
        public List<(string, string)> Shown = [];
        public List<(string, int)> Focus = [];
        public bool FailNext;

        public Sim(Catalog cat, Profile prof, JsonElement cfg)
        {
            Dec = new ExportDecoder { Clock = () => T };
            double D(string n, double d) => cfg.TryGetProperty(n, out var v) ? v.GetDouble() : d;
            Eng = new MappingEngine(prof, cat, b => { if (FailNext) { FailNext = false; return false; } Sent.Add(X(b)); return true; },
                new StateCache(Dec, D("stale_after_s", 2.0)), (u, up) => Shown.Add((u, X(up.Encode()))), (u, p) => Focus.Add((u, p)),
                cfg.TryGetProperty("allow_before_sync", out var ab) && ab.GetBoolean(), () => T,
                D("pot_interval_s", 0.033), D("rate_per_s", 300.0), (int)D("burst", 60));
        }

        public (object? Ret, List<string> Sent, List<(string, string)> Shown, List<(string, int)> Focus) Step(JsonElement s)
        {
            object? ret = null;
            switch (s.GetProperty("op").GetString())
            {
                case "time": T = s.GetProperty("t").GetDouble(); break;
                case "export": Dec.Feed(Convert.FromHexString(s.GetProperty("hex").GetString()!)); break;
                case "run":
                {
                    var c = s.GetProperty("connected");
                    ISet<string>? set = c.ValueKind == JsonValueKind.Null ? null : c.EnumerateArray().Select(x => x.GetString()!).ToHashSet();
                    ret = Eng.Run(set);
                    break;
                }
                case "stop": Eng.Stop(); break;
                case "input":
                    FailNext = s.TryGetProperty("fail_send", out var fs) && fs.GetBoolean();
                    ret = Eng.OnInput(s.GetProperty("dev").GetString()!,
                        new InputEvent((byte)s.GetProperty("id").GetInt32(), (byte)s.GetProperty("kind").GetInt32(), (sbyte)s.GetProperty("value").GetInt32(), 0));
                    FailNext = false;
                    break;
                case "refresh": ret = Eng.RefreshDisplays(); break;
                case "flush": ret = Eng.FlushPending(); break;
                case "offline": Eng.SetOffline(s.GetProperty("dev").GetString()!, s.GetProperty("on").GetBoolean()); break;
                default: throw new InvalidOperationException("unknown op");
            }
            var rec = (ret, Sent, Shown, Focus);
            Sent = []; Shown = []; Focus = [];
            return rec;
        }
    }

    [Fact]
    public void Scenarios_ReplayIdenticallyToPython()
    {
        int steps = 0, sent = 0;
        foreach (var sc in G.GetProperty("scenarios").EnumerateArray())
        {
            string name = sc.GetProperty("name").GetString()!;
            var prof = Profile.FromJson(sc.GetProperty("profile").GetRawText());
            var sim = new Sim(BuildCatalog(), prof, sc.GetProperty("cfg"));
            var stepsJ = sc.GetProperty("steps").EnumerateArray().ToList();
            var expJ = sc.GetProperty("expected").EnumerateArray().ToList();
            for (int i = 0; i < stepsJ.Count; i++)
            {
                var (ret, gotSent, gotShown, gotFocus) = sim.Step(stepsJ[i]);
                var exp = expJ[i];
                string where = $"{name} step {i}: {stepsJ[i]}";
                var er = exp.GetProperty("ret");
                if (er.ValueKind == JsonValueKind.Array)
                    Assert.True(er.EnumerateArray().Select(x => x.GetString()).SequenceEqual((List<string>)ret!), where);
                else if (er.ValueKind == JsonValueKind.Number) Assert.True(er.GetInt32() == (int)ret!, $"{where}: ret {ret} != {er}");
                else Assert.Null(ret);
                Assert.True(exp.GetProperty("sent").EnumerateArray().Select(x => x.GetString()).SequenceEqual(gotSent), $"{where}: sent [{string.Join(",", gotSent)}]");
                Assert.True(exp.GetProperty("shown").EnumerateArray().Select(x => (x[0].GetString()!, x[1].GetString()!)).SequenceEqual(gotShown), $"{where}: shown");
                Assert.True(exp.GetProperty("focus").EnumerateArray().Select(x => (x[0].GetString()!, x[1].GetInt32())).SequenceEqual(gotFocus), $"{where}: focus");
                steps++; sent += gotSent.Count;
            }
            var t = sc.GetProperty("totals");
            Assert.Equal(t.GetProperty("sent").GetInt64(), sim.Eng.Sent);
            Assert.Equal(t.GetProperty("rejected").GetInt64(), sim.Eng.Rejected);
            Assert.Equal(t.GetProperty("blocked").GetInt64(), sim.Eng.Blocked);
            Assert.Equal(t.GetProperty("throttled").GetInt64(), sim.Eng.Throttled);
            Assert.Equal(t.GetProperty("log").GetInt32(), sim.Eng.Log.Count);
        }
        Assert.True(steps > 4000 && sent > 250, $"replayed {steps} steps, {sent} datagrams");
    }

    [Fact]
    public void Validation_ProducesTheSameMessagesAsPython()
    {
        foreach (var v in G.GetProperty("validation").EnumerateArray())
        {
            var prof = Profile.FromJsonLenient(v.GetProperty("profile").GetRawText());
            var c = v.GetProperty("connected");
            ISet<string>? conn = c.ValueKind == JsonValueKind.Null ? null : c.EnumerateArray().Select(x => x.GetString()!).ToHashSet();
            var got = MappingRules.Validate(prof, BuildCatalog(), conn);
            var want = v.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!).ToList();
            Assert.True(want.SequenceEqual(got), $"{v.GetProperty("label")}:\nwant {string.Join(" | ", want)}\ngot  {string.Join(" | ", got)}");
        }
    }

    [Fact]
    public void DefaultActions_MatchPython()
    {
        var cat = BuildCatalog();
        foreach (var c in G.GetProperty("default_actions").EnumerateArray())
        {
            var (cw, ccw, press, release) = MappingRules.DefaultActions(c.GetProperty("input").GetString()!, cat.ById[c.GetProperty("control").GetString()!]);
            var got = new Dictionary<string, ActionDef?> { ["clockwise"] = cw, ["counterclockwise"] = ccw, ["press"] = press, ["release"] = release }
                .Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!);
            var want = c.GetProperty("actions").EnumerateObject().ToList();
            Assert.Equal(want.Count, got.Count);
            foreach (var w in want)
            {
                Assert.Equal(w.Value.GetProperty("action").GetString(), got[w.Name].Action);
                Assert.Equal(w.Value.GetProperty("step").GetInt32(), got[w.Name].Step);
                Assert.Equal(w.Value.GetProperty("value").ValueKind == JsonValueKind.Null ? null : w.Value.GetProperty("value").GetInt32(), got[w.Name].Value);
            }
        }
    }

    private static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is JsonObject oa && b is JsonObject ob)
            return oa.Count == ob.Count && oa.All(kv => ob.ContainsKey(kv.Key) && Same(kv.Value, ob[kv.Key]));
        if (a is JsonArray aa && b is JsonArray ab) return aa.Count == ab.Count && aa.Zip(ab).All(p => Same(p.First, p.Second));
        var va = a.AsValue(); var vb = b.AsValue();
        if (va.TryGetValue<double>(out var da) && vb.TryGetValue<double>(out var db)) return da == db;
        return va.ToJsonString() == vb.ToJsonString();
    }

    [Fact]
    public void ProfileJson_RoundTripsLikePython()
    {
        string raw = G.GetProperty("profile_roundtrip").GetRawText();
        var prof = Profile.FromJson(raw);
        Assert.True(Same(JsonNode.Parse(raw), JsonNode.Parse(prof.ToJson())), "C# re-serialisation differs from Python's JSON");
        Assert.Throws<FormatException>(() => Profile.FromJson("{\"schema_version\":\"9.9\",\"profile_name\":\"x\"}"));
    }
}
