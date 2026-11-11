using DcsFm1.Core;
using NAudio.Midi;

namespace DcsFm1.App;

/// <summary>Windows MIDI (WinMM) through NAudio. SysEx arrives on a driver thread; the controller queues it.</summary>
public sealed class NAudioBackend : IMidiBackend
{
    public IReadOnlyList<(int Index, string Name)> Inputs() =>
        Enumerable.Range(0, MidiIn.NumberOfDevices).Select(i => (i, MidiIn.DeviceInfo(i).ProductName)).ToList();

    public IReadOnlyList<(int Index, string Name)> Outputs() =>
        Enumerable.Range(0, MidiOut.NumberOfDevices).Select(i => (i, MidiOut.DeviceInfo(i).ProductName)).ToList();

    public IMidiPort Open(int inIndex, int outIndex, string name) => new NAudioPort(inIndex, outIndex, name);
}

public sealed class NAudioPort : IMidiPort
{
    private readonly MidiIn _in;
    private readonly MidiOut _out;
    public string Name { get; }
    public event Action<byte[]>? BytesReceived;

    public NAudioPort(int inIndex, int outIndex, string name)
    {
        Name = name;
        _in = new MidiIn(inIndex);
        try
        {
            _out = new MidiOut(outIndex);
        }
        catch
        {
            _in.Dispose();
            throw;
        }
        _in.SysexMessageReceived += (_, e) => BytesReceived?.Invoke(e.SysexBytes);
        _in.ErrorReceived += (_, _) => { };
        _in.CreateSysexBuffers(4096, 8);
        _in.Start();
    }

    public bool Faulted { get; private set; }

    public void Send(byte[] data)
    {
        if (Faulted) return;
        try { _out.SendBuffer(data); }
        catch (Exception e) when (e is NAudio.MmException or InvalidOperationException or ObjectDisposedException) { Faulted = true; }   // unplugged
    }

    public void Dispose()
    {
        try { _in.Stop(); } catch { /* closing */ }
        _in.Dispose();
        _out.Dispose();
    }
}
