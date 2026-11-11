using System.Text.RegularExpressions;

namespace DcsFm1.Core;

/// <summary>One opened FM-1: an input and an output. Bytes may arrive on any thread.</summary>
public interface IMidiPort : IDisposable
{
    string Name { get; }
    /// <summary>True after a send/receive failed (e.g. the unit was unplugged): the port is dead and gets replaced.</summary>
    bool Faulted { get; }
    void Send(byte[] data);
    event Action<byte[]>? BytesReceived;
}

public interface IMidiBackend
{
    IReadOnlyList<(int Index, string Name)> Inputs();
    IReadOnlyList<(int Index, string Name)> Outputs();
    IMidiPort Open(int inIndex, int outIndex, string name);
}

/// <summary>
/// Windows enumerates two identical FM-1 units under the same port name (WinMM numbers the second one), so ports
/// are paired by order of appearance and identity is resolved later by HELLO flash_uid (ADR-006).
/// </summary>
public static class MidiPairing
{
    public const string NameHint = "FM-1";

    /// <summary>The name without WinMM's numbering: a leading "2- " (WinMM) or a trailing " 1" (other stacks).</summary>
    public static string StripIndex(string name)
    {
        string s = Regex.Replace(name, @"^\d+-\s*", "");
        var parts = s.Split(' ');
        return parts.Length >= 2 && parts[^1].All(char.IsDigit) ? string.Join(' ', parts[..^1]) : s;
    }

    public static List<(int In, int Out, string Name)> Pair(IReadOnlyList<(int Index, string Name)> ins,
                                                            IReadOnlyList<(int Index, string Name)> outs, string hint = NameHint)
    {
        bool Match((int Index, string Name) p) => p.Name.Contains(hint, StringComparison.OrdinalIgnoreCase);
        var byIn = new Dictionary<string, List<(int Index, string Name)>>();
        var byOut = new Dictionary<string, List<(int Index, string Name)>>();
        foreach (var p in ins.Where(Match)) (byIn.TryGetValue(StripIndex(p.Name), out var a) ? a : byIn[StripIndex(p.Name)] = []).Add(p);
        foreach (var p in outs.Where(Match)) (byOut.TryGetValue(StripIndex(p.Name), out var a) ? a : byOut[StripIndex(p.Name)] = []).Add(p);
        var pairs = new List<(int, int, string)>();
        foreach (var (key, il) in byIn)
        {
            byOut.TryGetValue(key, out var ol);
            for (int k = 0; k < il.Count; k++)
                if (ol is not null && k < ol.Count) pairs.Add((il[k].Index, ol[k].Index, il[k].Name));
        }
        return pairs;
    }
}
