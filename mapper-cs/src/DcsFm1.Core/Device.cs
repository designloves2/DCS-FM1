namespace DcsFm1.Core;

/// <summary>
/// Mapper side of one physical device (one port). Sessions are keyed by flash_uid (ADR-006), never by port
/// index. Port of DeviceLink / DeviceManager in dcsfm1/device.py.
/// </summary>
public sealed class DeviceLink
{
    public const int ProtoMajor = 1;

    private readonly Action<byte[]> _send;
    private readonly Action<DeviceLink, InputEvent> _onInput;
    public FrameParser Parser { get; } = new();
    public ushort SessionId { get; }
    public Hello? Hello { get; private set; }
    public Capabilities? Caps { get; private set; }
    public int? LastSeq { get; private set; }
    public long LostEvents { get; private set; }
    public Heartbeat? LastHeartbeat { get; private set; }
    public Status? LastStatus { get; private set; }
    public bool Closed { get; set; }
    public Func<double> Clock { get; set; } = () => Environment.TickCount64 / 1000.0;
    public double LastRx { get; set; }
    public event Action<DeviceLink>? HelloAccepted;
    public Action<string>? Warn { get; set; }

    public DeviceLink(Action<byte[]> send, Action<DeviceLink, InputEvent>? onInput = null, ushort sessionId = 1)
    {
        _send = send;
        _onInput = onInput ?? ((_, _) => { });
        SessionId = sessionId;
        LastRx = Clock();
    }

    public string? Uid => Hello?.UidHex;

    public void Send(byte type, byte[]? payload = null) => _send(Protocol.Encode(type, payload ?? []));

    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (var (t, pl) in Parser.Feed(data))
        {
            LastRx = Clock();
            try { Dispatch(t, pl); }
            catch (MessageException e) { Warn?.Invoke($"bad message type 0x{t:X2}: {e.Message}"); }
        }
    }

    private void Dispatch(byte t, byte[] pl)
    {
        switch (t)
        {
            case Msg.Hello:
            {
                var h = Hello.Decode(pl);
                bool ok = h.ProtoMajor == ProtoMajor;
                Hello = ok ? h : null;
                LastSeq = null;
                Send(Msg.HelloAck, new HelloAck(SessionId, (byte)(ok ? 0 : 1), (byte)(ok ? 0 : h.ProtoMajor)).Encode());
                if (ok) Send(Msg.GetCaps);
                if (Uid is not null) HelloAccepted?.Invoke(this);
                return;
            }
            case Msg.Caps:
                Caps = Capabilities.Decode(pl);
                return;
        }
        if (Hello is null) { Warn?.Invoke($"message 0x{t:X2} before HELLO ignored"); return; }
        switch (t)
        {
            case Msg.InputEvent:
            {
                var ev = InputEvent.Decode(pl);
                if (LastSeq is { } last)
                {
                    int gap = (ev.Sequence - last - 1) & 0xFFFF;
                    if (gap != 0 && gap < 0x8000)
                    {
                        LostEvents += gap;
                        Warn?.Invoke($"input event gap: {gap} lost");
                    }
                }
                LastSeq = ev.Sequence;
                _onInput(this, ev);
                break;
            }
            case Msg.Heartbeat: LastHeartbeat = Heartbeat.Decode(pl); break;
            case Msg.Status: LastStatus = Status.Decode(pl); break;
            case Msg.Ping: Send(Msg.Pong, pl); break;
            case Msg.Goodbye: Closed = true; break;
        }
    }

    public void Show(DisplayUpdate upd) => Send(Msg.DisplayUpdate, upd.Encode());
}

/// <summary>Owns all links; resolves identity by flash_uid and records port-order changes.</summary>
public sealed class DeviceManager
{
    public List<DeviceLink> Links { get; } = [];
    public Dictionary<string, int> Known { get; } = [];         // uid -> port index last seen on
    public List<string> SwapEvents { get; } = [];

    public DeviceLink AddPort(int portIndex, Action<byte[]> send, Action<DeviceLink, InputEvent> onInput)
    {
        var link = new DeviceLink(send, onInput, (ushort)(Links.Count + 1));
        Links.Add(link);
        link.HelloAccepted += l =>
        {
            if (Known.TryGetValue(l.Uid!, out int prev) && prev != portIndex) SwapEvents.Add(l.Uid!);
            Known[l.Uid!] = portIndex;
        };
        return link;
    }
}

/// <summary>Software stand-in for the firmware (spec 18.2 A): HELLO, inputs, display buffer, fault injection.</summary>
public sealed class VirtualFm1
{
    /// <summary>Same ids as firmware/dcs_fm1/app.c: buttons 1..14, encoders 20..26, MASTER 30, keys 32..58.</summary>
    public static IReadOnlyList<(byte Id, byte Kind)> Inputs { get; } =
        [.. Enumerable.Range(1, 14).Select(i => ((byte)i, Msg.KindButton)),
         .. Enumerable.Range(0, 7).Select(i => ((byte)(20 + i), Msg.KindEncoder)),
         (30, Msg.KindPot),
         .. Enumerable.Range(0, 27).Select(k => ((byte)(32 + k), Msg.KindButton))];

    private readonly Action<byte[]> _send;
    private readonly FrameParser _parser = new();
    private double _hbAt = -1e9;

    public byte[] FlashUid { get; }
    public int Jedec { get; }
    public ushort Seq { get; private set; }
    public ushort? SessionId { get; private set; }
    public Dictionary<int, DisplayUpdate> Display { get; } = [];
    public int? FocusPage { get; private set; }
    public double FocusAt { get; private set; } = -1e9;
    public int DropNextEvents { get; set; }
    public bool Alive { get; private set; } = true;
    public Func<double> Clock { get; set; } = () => Environment.TickCount64 / 1000.0;

    public VirtualFm1(Action<byte[]> send, byte[] flashUid, int jedec = 0x856014)
    {
        _send = send; FlashUid = flashUid; Jedec = jedec;
    }

    private void Tx(byte type, byte[]? payload = null)
    {
        if (Alive) _send(Protocol.Encode(type, payload ?? []));
    }

    public void Boot() => Tx(Msg.Hello, new Hello(1, 0, 0, 1, 1, 0, (byte)Inputs.Count, 1, FlashUid).Encode());

    public void Feed(ReadOnlySpan<byte> data)
    {
        if (!Alive) return;
        foreach (var (t, pl) in _parser.Feed(data))
        {
            switch (t)
            {
                case Msg.HelloAck:
                {
                    var a = HelloAck.Decode(pl);
                    SessionId = a.Result == 0 ? a.SessionId : null;
                    break;
                }
                case Msg.HelloReq: Boot(); break;
                case Msg.GetCaps: Tx(Msg.Caps, new Capabilities(Inputs).Encode()); break;
                case Msg.DisplayUpdate:
                {
                    var u = DcsFm1.Core.DisplayUpdate.Decode(pl);
                    Display[u.Page] = u;
                    break;
                }
                case Msg.Focus when pl.Length >= 1:
                    FocusPage = pl[0];
                    FocusAt = Clock();
                    break;
                case Msg.Ping: Tx(Msg.Pong, pl); break;
            }
        }
    }

    public void Event(byte inputId, byte kind, int value)
    {
        var ev = new InputEvent(inputId, kind, (sbyte)value, Seq);
        Seq = (ushort)(Seq + 1);
        if (DropNextEvents > 0) { DropNextEvents--; return; }
        Tx(Msg.InputEvent, ev.Encode());
    }

    public void Press(byte id) => Event(id, Msg.KindButton, 1);
    public void Release(byte id) => Event(id, Msg.KindButton, 0);
    public void LongPress(byte id) => Event(id, Msg.KindButton, 2);
    public void Turn(byte id, int delta) => Event(id, Msg.KindEncoder, delta);
    public void SetPot(int value) => Event(30, Msg.KindPot, value);

    /// <summary>Call often; sends one HEARTBEAT per <paramref name="every"/> seconds once the Mapper accepted us.</summary>
    public void TickHeartbeat(double now, double every = 1.0)
    {
        if (SessionId is null || now - _hbAt < every) return;
        _hbAt = now;
        Heartbeat((uint)(now * 1000));
    }

    public void Heartbeat(uint uptimeMs) =>
        Tx(Msg.Heartbeat, new Heartbeat(uptimeMs, (ushort)((Seq - 1) & 0xFFFF)).Encode());

    public void Disconnect() => Alive = false;
}
