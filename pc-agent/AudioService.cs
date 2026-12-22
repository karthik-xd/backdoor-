using System.Runtime.InteropServices;

namespace PcAgent;

public static class AudioService
{
    public static (int Volume, bool Muted) GetState()
    {
        try
        {
            var endpoint = GetEndpointVolume();
            if (endpoint is null) return (0, false);
            try
            {
                Marshal.ThrowExceptionForHR(endpoint.GetMasterVolumeLevelScalar(out var scalar));
                Marshal.ThrowExceptionForHR(endpoint.GetMute(out var muted));
                return ((int)Math.Round(scalar * 100f), muted);
            }
            finally
            {
                Marshal.ReleaseComObject(endpoint);
            }
        }
        catch
        {
            return (0, false);
        }
    }

    public static (int Volume, bool Muted) SetState(int? volumePercent, bool? muted)
    {
        try
        {
            var endpoint = GetEndpointVolume();
            if (endpoint is null) return (0, false);
            try
            {
                if (volumePercent.HasValue)
                {
                    var scalar = Math.Clamp(volumePercent.Value / 100f, 0f, 1f);
                    var guid = Guid.Empty;
                    Marshal.ThrowExceptionForHR(endpoint.SetMasterVolumeLevelScalar(scalar, ref guid));
                }

                if (muted.HasValue)
                {
                    var guid = Guid.Empty;
                    Marshal.ThrowExceptionForHR(endpoint.SetMute(muted.Value, ref guid));
                }

                Marshal.ThrowExceptionForHR(endpoint.GetMasterVolumeLevelScalar(out var outScalar));
                Marshal.ThrowExceptionForHR(endpoint.GetMute(out var outMuted));
                return ((int)Math.Round(outScalar * 100f), outMuted);
            }
            finally
            {
                Marshal.ReleaseComObject(endpoint);
            }
        }
        catch
        {
            return (0, false);
        }
    }

    private static IAudioEndpointVolume? GetEndpointVolume()
    {
        var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (enumeratorType is null) return null;

        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType)!;
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var device));
            try
            {
                var iid = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var obj));
                return (IAudioEndpointVolume)obj;
            }
            finally
            {
                Marshal.ReleaseComObject(device);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
