using System.Runtime.InteropServices;

namespace KidsPc.Shell;

/// <summary>One speaker/headset or microphone Windows knows about.</summary>
public sealed record SoundDevice(string Id, string Name, bool IsDefault);

/// <summary>
/// Volume, mute, and which speakers or headset (and which microphone) Windows uses, for the bar's Sound button. With
/// Settings and the Windows taskbar gone, this is the only way he can turn the sound down or switch to his headset.
/// Everything here is per-account and needs no admin rights. Uses Windows' Core Audio directly (no extra package);
/// switching the default device goes through the same IPolicyConfig interface the Sound control panel uses.
/// </summary>
internal static class Sound
{
    /// <summary>Volume of the default speakers, 0 to 1, or null when there are none.</summary>
    public static float? Volume
    {
        get { try { using var v = Endpoint(); return v?.Get(); } catch { return null; } }
    }

    public static void SetVolume(float level)
    {
        try { using var v = Endpoint(); v?.Set(Math.Clamp(level, 0f, 1f)); } catch { /* no speakers right now */ }
    }

    public static bool Muted
    {
        get { try { using var v = Endpoint(); return v?.Muted() ?? false; } catch { return false; } }
    }

    public static void SetMuted(bool on)
    {
        try { using var v = Endpoint(); v?.Mute(on); } catch { /* no speakers right now */ }
    }

    /// <summary>Speakers and headsets (output: true) or microphones (output: false) that are plugged in now.</summary>
    public static List<SoundDevice> Devices(bool output)
    {
        var list = new List<SoundDevice>();
        try
        {
            var en = Enumerator();
            var flow = output ? EDataFlow.Render : EDataFlow.Capture;
            string? def = null;
            try { Check(en.GetDefaultAudioEndpoint(flow, ERole.Multimedia, out var d)); Check(d.GetId(out def)); Marshal.ReleaseComObject(d); }
            catch { /* none chosen */ }
            Check(en.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out var all));
            Check(all.GetCount(out var n));
            for (uint i = 0; i < n; i++)
            {
                Check(all.Item(i, out var dev));
                try
                {
                    Check(dev.GetId(out var id));
                    list.Add(new SoundDevice(id, FriendlyName(dev) ?? (output ? "Speakers" : "Microphone"), id == def));
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            Marshal.ReleaseComObject(all);
            Marshal.ReleaseComObject(en);
        }
        catch { /* Windows audio not answering: an empty list */ }
        return list;
    }

    /// <summary>Makes a device the one Windows uses for everything (games, Chrome, voice chat).</summary>
    public static bool MakeDefault(string id)
    {
        try
        {
            var pc = (IPolicyConfig)new PolicyConfigClient();
            foreach (var role in new[] { ERole.Console, ERole.Multimedia, ERole.Communications })
                Check(pc.SetDefaultEndpoint(id, role));
            Marshal.ReleaseComObject(pc);
            return true;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ Core Audio

    private static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

    private sealed class Vol(IAudioEndpointVolume v, IMMDevice dev) : IDisposable
    {
        private static Guid _ctx = Guid.Empty;
        public float Get() { Check(v.GetMasterVolumeLevelScalar(out var l)); return l; }
        public void Set(float l) => Check(v.SetMasterVolumeLevelScalar(l, ref _ctx));
        public bool Muted() { Check(v.GetMute(out var m)); return m; }
        public void Mute(bool on) => Check(v.SetMute(on, ref _ctx));
        public void Dispose() { Marshal.ReleaseComObject(v); Marshal.ReleaseComObject(dev); }
    }

    private static Vol? Endpoint()
    {
        var en = Enumerator();
        try
        {
            if (en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var dev) != 0 || dev is null) return null;
            var iid = typeof(IAudioEndpointVolume).GUID;
            Check(dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o));
            return new Vol((IAudioEndpointVolume)o, dev);
        }
        finally { Marshal.ReleaseComObject(en); }
    }

    private static string? FriendlyName(IMMDevice dev)
    {
        if (dev.OpenPropertyStore(STGM_READ, out var store) != 0) return null;
        try
        {
            var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try { return pv.vt == VT_LPWSTR ? Marshal.PtrToStringUni(pv.p) : null; }
            finally { PropVariantClear(ref pv); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    private const uint DEVICE_STATE_ACTIVE = 1;
    private const int CLSCTX_ALL = 23, STGM_READ = 0;
    private const ushort VT_LPWSTR = 31;
    private enum EDataFlow { Render = 0, Capture = 1 }
    private enum ERole { Console = 0, Multimedia = 1, Communications = 2 }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid fmtid; public int pid; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort vt; public ushort r1, r2, r3; public IntPtr p; public IntPtr p2; }
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant pv);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumerator;
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] private class PolicyConfigClient;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow flow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow flow, ERole role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint n);
        [PreserveSig] int Item(uint i, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint n);
        [PreserveSig] int GetAt(uint i, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint n);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    /// <summary>Undocumented but stable since Windows 7: what the Sound control panel calls to change the default device.
    /// Only the slot order matters; the first ten are not used here.</summary>
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
