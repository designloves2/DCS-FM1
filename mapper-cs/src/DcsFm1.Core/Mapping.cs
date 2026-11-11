using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DcsFm1.Core.DcsBios;

namespace DcsFm1.Core;

/// <summary>Logical action of a mapping. step: INC/DEC multiples of the control's step; value: SET; values: CYCLE.</summary>
public sealed class ActionDef
{
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("step")] public int Step { get; set; } = 1;
    [JsonPropertyName("value")] public int? Value { get; set; }
    [JsonPropertyName("values")] public List<int> Values { get; set; } = [];

    public ActionDef() { }
    public ActionDef(string action, int step = 1, int? value = null) { Action = action; Step = step; Value = value; }
}

public sealed class DisplayCfg
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("show_label")] public bool ShowLabel { get; set; } = true;
    [JsonPropertyName("show_value")] public bool ShowValue { get; set; } = true;
    [JsonPropertyName("show_unit")] public bool ShowUnit { get; set; } = true;
    [JsonPropertyName("stale_timeout_ms")] public int StaleTimeoutMs { get; set; } = 1000;
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("unit")] public string Unit { get; set; } = "";
    [JsonPropertyName("page")] public int Page { get; set; }
    /// <summary>always | on_input | on_change (spec 9.3)</summary>
    [JsonPropertyName("mode")] public string Mode { get; set; } = "always";
    [JsonPropertyName("hold_s")] public double HoldS { get; set; } = 2.0;
    /// <summary>auto (knob for encoder/pot, button for button) | text</summary>
    [JsonPropertyName("widget")] public string Widget { get; set; } = "auto";
}

public sealed class Mapping
{
    [JsonPropertyName("mapping_id")] public string MappingId { get; set; } = "";
    [JsonPropertyName("input_type")] public string InputType { get; set; } = "";
    [JsonPropertyName("input_id")] public int InputId { get; set; }
    [JsonPropertyName("control_id")] public string ControlId { get; set; } = "";
    [JsonPropertyName("clockwise")] public ActionDef? Clockwise { get; set; }
    [JsonPropertyName("counterclockwise")] public ActionDef? Counterclockwise { get; set; }
    [JsonPropertyName("press")] public ActionDef? Press { get; set; }
    [JsonPropertyName("release")] public ActionDef? Release { get; set; }
    [JsonPropertyName("long_press")] public ActionDef? LongPress { get; set; }
    [JsonPropertyName("invert")] public bool Invert { get; set; }
    [JsonPropertyName("display")] public DisplayCfg Display { get; set; } = new();

    public ActionDef? Act(string name) => name switch
    {
        "clockwise" => Clockwise, "counterclockwise" => Counterclockwise, "press" => Press,
        "release" => Release, "long_press" => LongPress, _ => null,
    };
}

public sealed class DeviceProfile
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("alias")] public string Alias { get; set; } = "";
    [JsonPropertyName("mappings")] public List<Mapping> Mappings { get; set; } = [];
}

public sealed class Profile
{
    public const string SchemaVersion = "1.0";
    [JsonPropertyName("schema_version")] public string Schema { get; set; } = SchemaVersion;
    [JsonPropertyName("profile_name")] public string ProfileName { get; set; } = "untitled";
    [JsonPropertyName("aircraft")] public string Aircraft { get; set; } = "FA-18C";
    [JsonPropertyName("devices")] public List<DeviceProfile> Devices { get; set; } = [];

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    /// <summary>Parses without the schema check (to validate profiles of another version).</summary>
    public static Profile FromJsonLenient(string text) =>
        JsonSerializer.Deserialize<Profile>(text, Opts) ?? throw new JsonException("bad profile");

    public static Profile FromJson(string text)
    {
        var node = JsonNode.Parse(text) ?? throw new JsonException("empty profile");
        string? ver = node["schema_version"]?.GetValue<string>();
        if (ver != SchemaVersion) throw new FormatException($"unsupported schema_version '{ver}'");
        return JsonSerializer.Deserialize<Profile>(text, Opts) ?? throw new JsonException("bad profile");
    }
}

public sealed class ResolveException(string message) : Exception(message);

/// <summary>Action resolution, validation (spec 8.3) and default suggestions. Port of dcsfm1/mapping.py.</summary>
public static class MappingRules
{
    public static readonly HashSet<string> Actions = ["INC", "DEC", "TOGGLE", "SET", "PRESS", "RELEASE", "CYCLE"];
    public static readonly HashSet<string> InputTypes = ["button", "encoder", "pot"];
    public static readonly HashSet<string> DisplayModes = ["always", "on_input", "on_change"];

    /// <summary>Maps a logical action to (interface, argument) using only inputs the control declares.</summary>
    public static (string Iface, object Arg) Resolve(Control control, ActionDef act, int count = 1)
    {
        InputSpec? Find(string i) => control.Inputs.FirstOrDefault(x => x.Interface == i);
        string a = act.Action;
        if (a is "INC" or "DEC")
        {
            int sign = a == "INC" ? 1 : -1;
            var vs = Find("variable_step");
            if (vs is not null)
            {
                long delta = (long)sign * act.Step * (vs.SuggestedStep ?? 0) * count;
                if (delta == 0) throw new ResolveException("variable_step has no suggested_step");
                long mx = vs.MaxValue ?? 0;
                return ("variable_step", Math.Max(-mx, Math.Min(mx, delta)));
            }
            if (Find("fixed_step") is not null) return ("fixed_step", a);
            throw new ResolveException($"{control.Identifier}: no step input for {a}");
        }
        if (a == "TOGGLE")
        {
            if (control.Inputs.Any(i => i.Interface == "action" && i.Argument == "TOGGLE")) return ("action", "TOGGLE");
            throw new ResolveException($"{control.Identifier}: no TOGGLE action");
        }
        if (a is "SET" or "PRESS" or "RELEASE")
        {
            var ss = Find("set_state") ?? throw new ResolveException($"{control.Identifier}: no set_state input");
            int? v = a == "PRESS" ? 1 : a == "RELEASE" ? 0 : act.Value;
            if (v is null || v < 0 || v > (ss.MaxValue ?? 0))
                throw new ResolveException($"{control.Identifier}: {a} value {(v is null ? "None" : v.ToString())} out of range");
            return ("set_state", (long)v);
        }
        if (a == "CYCLE") throw new ResolveException("CYCLE is resolved by the engine");
        throw new ResolveException($"unknown action '{a}'");
    }

    public static List<string> Validate(Profile profile, Catalog catalog, ISet<string>? connected = null)
    {
        var errs = new List<string>();
        if (profile.Schema != Profile.SchemaVersion) errs.Add($"schema_version '{profile.Schema}' unsupported");
        var seen = new Dictionary<(string, string, int), string>();
        foreach (var dev in profile.Devices)
        {
            string who = dev.Alias.Length > 0 ? dev.Alias : dev.DeviceId;
            if (connected is not null && !connected.Contains(dev.DeviceId)) errs.Add($"device {who}: not connected");
            foreach (var m in dev.Mappings)
            {
                string w = $"{who}/{m.MappingId}";
                if (!InputTypes.Contains(m.InputType)) errs.Add($"{w}: bad input type '{m.InputType}'");
                var key = (dev.DeviceId, m.InputType, m.InputId);
                if (seen.TryGetValue(key, out var other)) errs.Add($"{w}: input already mapped by {other} (duplicate)");
                seen[key] = m.MappingId;
                if (!DisplayModes.Contains(m.Display.Mode)) errs.Add($"{w}: unknown display mode '{m.Display.Mode}'");
                if (m.Display.Enabled)
                {
                    var pk = (dev.DeviceId, "page", m.Display.Page);
                    if (seen.TryGetValue(pk, out var po)) errs.Add($"{w}: display page {m.Display.Page} already used by {po}");
                    seen[pk] = m.MappingId;
                }
                if (!catalog.ById.TryGetValue(m.ControlId, out var ctrl))
                {
                    errs.Add($"{w}: control '{m.ControlId}' not in catalog");
                    continue;
                }
                foreach (var name in new[] { "clockwise", "counterclockwise", "press", "release", "long_press" })
                {
                    var act = m.Act(name);
                    if (act is null) continue;
                    if (!Actions.Contains(act.Action)) { errs.Add($"{w}.{name}: unknown action '{act.Action}'"); continue; }
                    if (act.Action is "INC" or "DEC" && act.Step < 1) { errs.Add($"{w}.{name}: step must be >= 1"); continue; }
                    try
                    {
                        if (act.Action == "CYCLE")
                        {
                            var sm = ctrl.Inputs.FirstOrDefault(i => i.Interface == "set_state");
                            if (sm is null || act.Values.Count == 0 || act.Values.Any(v => v < 0 || v > (sm.MaxValue ?? 0)))
                                throw new ResolveException("CYCLE needs set_state and in-range values");
                        }
                        else Resolve(ctrl, act);
                    }
                    catch (ResolveException e) { errs.Add($"{w}.{name}: {e.Message}"); }
                }
                if (m.InputType == "encoder" && m.Clockwise is null && m.Counterclockwise is null) errs.Add($"{w}: encoder has no action");
                if (m.InputType == "button" && m.Press is null && m.Release is null && m.LongPress is null) errs.Add($"{w}: button has no action");
                if (m.InputType == "pot" && !ctrl.Inputs.Any(i => i.Interface == "set_state")) errs.Add($"{w}: pot needs a set_state control");
            }
        }
        return errs;
    }

    /// <summary>Suggested actions for a freshly assigned control: (clockwise, counterclockwise, press, release).</summary>
    public static (ActionDef? Cw, ActionDef? Ccw, ActionDef? Press, ActionDef? Release) DefaultActions(string inputType, Control c)
    {
        bool has(string i) => c.Inputs.Any(x => x.Interface == i);
        bool toggle = c.Inputs.Any(i => i.Interface == "action" && i.Argument == "TOGGLE");
        if (inputType == "encoder" && (has("variable_step") || has("fixed_step")))
            return (new ActionDef("INC"), new ActionDef("DEC"), null, null);
        if (inputType == "button")
        {
            if (toggle) return (null, null, new ActionDef("TOGGLE"), null);
            if (has("set_state"))
            {
                int mx = c.Inputs.First(i => i.Interface == "set_state").MaxValue ?? 0;
                return mx == 1 ? (null, null, new ActionDef("PRESS"), new ActionDef("RELEASE"))
                               : (null, null, new ActionDef("SET", 1, mx), null);
            }
            if (has("fixed_step")) return (null, null, new ActionDef("INC"), null);
        }
        return (null, null, null, null);
    }
}
