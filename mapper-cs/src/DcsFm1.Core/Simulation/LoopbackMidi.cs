namespace DcsFm1.Core.Simulation;

/// <summary>
/// A MIDI backend with one virtual FM-1 wired in: device bytes are raised from whatever thread calls the device
/// (like a driver callback), Mapper bytes are fed to the device on the sending thread. Lets the demo, the benchmark
/// and the tests run the real controller path (queue, core thread) without hardware.
/// </summary>
public sealed class LoopbackBackend : IMidiBackend
{
    public const string PortName = "FM-1";
    private LoopbackPort? _port;

    public VirtualFm1 Device { get; }

    public LoopbackBackend(byte[] flashUid)
    {
        LoopbackPort port = null!;
        Device = new VirtualFm1(b => port.Raise(b), flashUid);
        port = _port = new LoopbackPort(Device);
    }

    public IReadOnlyList<(int Index, string Name)> Inputs() => [(0, PortName)];
    public IReadOnlyList<(int Index, string Name)> Outputs() => [(0, PortName)];
    public IMidiPort Open(int inIndex, int outIndex, string name) => _port!;
}

public sealed class LoopbackPort(VirtualFm1 dev) : IMidiPort
{
    public string Name => LoopbackBackend.PortName;
    public bool Faulted => false;
    public event Action<byte[]>? BytesReceived;

    public void Raise(byte[] bytes) => BytesReceived?.Invoke(bytes);
    public void Send(byte[] data) => dev.Feed(data);
    public void Dispose() { }            // the virtual unit stays; the Mapper just stops listening
}
