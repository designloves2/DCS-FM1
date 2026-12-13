using System.Runtime.InteropServices;

namespace DcsFm1.App;

/// <summary>Master volume of the default playback device (Windows Core Audio), set as an absolute 0..100.</summary>
internal static class SystemVolume
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class Enumerator;

    // only the methods we call are named; the others keep their places in the vtable
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints();
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEndpointVolume
    {
        void RegisterControlChangeNotify();
        void UnregisterControlChangeNotify();
        void GetChannelCount();
        void SetMasterVolumeLevel();
        void SetMasterVolumeLevelScalar(float level, IntPtr context);
    }

    public static void Set(int percent)
    {
        var enumerator = (IDeviceEnumerator)new Enumerator();
        enumerator.GetDefaultAudioEndpoint(0, 1, out var device);     // playback, multimedia
        var iid = typeof(IEndpointVolume).GUID;
        device.Activate(ref iid, 23, IntPtr.Zero, out var volume);
        ((IEndpointVolume)volume).SetMasterVolumeLevelScalar(Math.Clamp(percent, 0, 100) / 100f, IntPtr.Zero);
        Marshal.ReleaseComObject(volume);
        Marshal.ReleaseComObject(device);
        Marshal.ReleaseComObject(enumerator);
    }
}
