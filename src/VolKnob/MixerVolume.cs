using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VolKnob;

/// <summary>
/// Changes Spotify's own slider in the Windows volume mixer (Core Audio session volume).
/// Works without internet or a Spotify account, but is a separate control from the
/// volume slider inside the Spotify app.
/// </summary>
internal static class MixerVolume
{
    // Enumerating audio sessions can take tens of ms with many apps playing, so it runs
    // on its own thread, in order, and never blocks the UI / input thread.
    private static readonly System.Collections.Concurrent.BlockingCollection<Action> Queue = new();

    static MixerVolume()
    {
        new Thread(() =>
        {
            foreach (var work in Queue.GetConsumingEnumerable())
            {
                try { work(); }
                catch (Exception ex) { Log.Write("Mixer error: " + ex.Message); }
            }
        }) { IsBackground = true, Name = "VolKnob mixer" }.Start();
    }

    public static void NudgeAsync(int deltaPercent) => Queue.Add(() => Nudge(deltaPercent));
    public static void ToggleMuteAsync() => Queue.Add(() => ToggleMute());

    private const uint DEVICE_STATE_ACTIVE = 1;
    private const uint CLSCTX_ALL = 23;

    /// <returns>true if at least one Spotify audio session was found.</returns>
    public static bool Nudge(int deltaPercent) => ForEachSpotifySession(volume =>
    {
        volume.GetMasterVolume(out float level);
        float next = Math.Clamp(level + deltaPercent / 100f, 0f, 1f);
        var context = Guid.Empty;
        volume.SetMasterVolume(next, ref context);
    });

    /// <summary>Mutes or unmutes Spotify in the Windows mixer. All Spotify sessions follow the first one.</summary>
    public static bool ToggleMute()
    {
        int? target = null;
        return ForEachSpotifySession(volume =>
        {
            if (target == null)
            {
                volume.GetMute(out int muted);
                target = muted != 0 ? 0 : 1;
            }
            var context = Guid.Empty;
            volume.SetMute(target.Value, ref context);
        });
    }

    private static bool ForEachSpotifySession(Action<ISimpleAudioVolume> apply)
    {
        bool found = false;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            if (enumerator.EnumAudioEndpoints(EDataFlow.Render, DEVICE_STATE_ACTIVE, out var devices) != 0) return false;
            try
            {
                devices.GetCount(out uint count);
                for (uint i = 0; i < count; i++)
                {
                    if (devices.Item(i, out var device) != 0) continue;
                    try { found |= ApplyOnDevice(device, apply); }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(devices); }
        }
        catch (Exception ex) { Log.Write("Mixer error: " + ex.Message); }
        finally { Marshal.ReleaseComObject(enumerator); }
        return found;
    }

    private static bool ApplyOnDevice(IMMDevice device, Action<ISimpleAudioVolume> apply)
    {
        var iid = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object managerObj) != 0) return false;
        var manager = (IAudioSessionManager2)managerObj;
        bool found = false;
        try
        {
            if (manager.GetSessionEnumerator(out var sessions) != 0) return false;
            try
            {
                sessions.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out object session) != 0) continue;
                    try
                    {
                        ((IAudioSessionControl2)session).GetProcessId(out uint pid);
                        if (!IsSpotify(pid)) continue;
                        apply((ISimpleAudioVolume)session);
                        found = true;
                    }
                    finally { Marshal.ReleaseComObject(session); }
                }
            }
            finally { Marshal.ReleaseComObject(sessions); }
        }
        finally { Marshal.ReleaseComObject(manager); }
        return found;
    }

    private static bool IsSpotify(uint pid)
    {
        if (pid == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName.Equals("Spotify", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ---- Core Audio COM interop (only the methods we need, in vtable order) ----

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    private enum EDataFlow { Render = 0, Capture = 1, All = 2 }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid param);
        [PreserveSig] int SetGroupingParam(IntPtr param, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int mute, ref Guid context);
        [PreserveSig] int GetMute(out int mute);
    }
}
