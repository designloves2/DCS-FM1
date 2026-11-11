namespace DcsFm1.Core.DcsBios;

/// <summary>
/// DCS-BIOS export stream decoder (developerguide.adoc): frames start with 55 55 55 55, then writes
/// "addr u16 LE, len u16 LE, data". Port of dcsbios/export.py, same byte-level behaviour.
/// </summary>
public sealed class ExportDecoder
{
    public const int StateSize = 0x10000;
    private static readonly byte[] Sync = [0x55, 0x55, 0x55, 0x55];

    public byte[] State { get; } = new byte[StateSize];
    public long Frames { get; private set; }
    public double? LastFrameTime { get; private set; }
    public long DroppedBytes { get; private set; }
    public Func<double> Clock { get; set; } = () => Environment.TickCount64 / 1000.0;
    public event Action? FrameSynced;

    private int _syncRun, _st, _addr, _len, _bufStart;
    private bool _synced;
    private readonly List<byte> _buf = [];

    /// <summary>Call after a stream gap (lost packets): resync on the next 55 55 55 55.</summary>
    public void Reset() { _synced = false; _syncRun = 0; _st = 0; }

    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            if (b == 0x55)
            {
                _syncRun++;
                if (_syncRun == 4) { FrameSync(); continue; }
            }
            else
            {
                _syncRun = 0;
            }
            if (!_synced) { DroppedBytes++; continue; }
            Byte(b);
        }
    }

    private void FrameSync()
    {
        if (!_synced) DroppedBytes -= 3;                  // the leading 0x55s were counted before sync was known
        _synced = true;
        _st = 0;
        _syncRun = 0;
        Frames++;
        LastFrameTime = Clock();
        FrameSynced?.Invoke();
    }

    private void Byte(byte b)
    {
        switch (_st)
        {
            case 0: _addr = b; _st = 1; break;
            case 1: _addr |= b << 8; _st = 2; break;
            case 2: _len = b; _st = 3; break;
            case 3:
                _len |= b << 8;
                _st = _len != 0 ? 4 : 0;
                _bufStart = _addr;
                _buf.Clear();
                break;
            default:
                _buf.Add(b);
                if (_buf.Count >= _len) { Commit(_bufStart, _buf); _st = 0; }
                break;
        }
    }

    private void Commit(int addr, List<byte> data)
    {
        int end = addr + data.Count;
        if (end > StateSize) { DroppedBytes += data.Count; return; }
        for (int i = 0; i < data.Count; i++) State[addr + i] = data[i];
    }

    public int ReadInt(OutputSpec o)
    {
        int lo = State[o.Address], hi = State[o.Address + 1];
        return (((hi << 8) | lo) & o.Mask) >> o.ShiftBy;
    }

    public string ReadString(OutputSpec o)
    {
        int n = o.MaxLength ?? 0;
        int len = 0;
        while (len < n && o.Address + len < StateSize && State[o.Address + len] != 0) len++;
        // Python slices past the end silently; the NUL split keeps only the text before it
        string s = System.Text.Encoding.ASCII.GetString(State, o.Address, len);
        return s.TrimEnd();
    }
}

/// <summary>Freshness: values are null when the stream is stale or has never synced (spec 6.2).</summary>
public sealed class StateCache(ExportDecoder decoder, double staleAfterSeconds = 2.0)
{
    public ExportDecoder Decoder { get; } = decoder;
    public double StaleAfterSeconds { get; set; } = staleAfterSeconds;

    public bool IsStale(double? now = null)
    {
        if (Decoder.LastFrameTime is not { } t) return true;
        return ((now ?? Decoder.Clock()) - t) > StaleAfterSeconds;
    }

    public object? Get(OutputSpec o, double? now = null)
    {
        if (IsStale(now)) return null;
        return o.Type == "string" ? Decoder.ReadString(o) : Decoder.ReadInt(o);
    }
}
