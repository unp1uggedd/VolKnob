using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VolKnob;

/// <summary>An app with at least one audio session in the Windows volume mixer.</summary>
internal sealed record MixerApp(string ProcessName, string DisplayName, string? ExePath, float Volume, bool Muted);

/// <summary>
/// Per-app volume in the Windows volume mixer (Core Audio session volume), plus a snapshot of
/// the mixer for the VolKnob window. Works without internet or any account.
/// </summary>
internal static class MixerVolume
{
    public const string SpotifyProcess = "Spotify";

    // Enumerating audio sessions can take tens of ms with many apps playing, so changes run
    // on their own thread, in order, and never block the UI / input thread.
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

    public static void NudgeAsync(int deltaPercent) => NudgeAsync(new[] { SpotifyProcess }, false, deltaPercent);
    public static void ToggleMuteAsync() => ToggleMuteAsync(new[] { SpotifyProcess }, false);

    /// <summary>Moves every listed app's slider (and the master volume if asked) by the same step.</summary>
    public static void NudgeAsync(IReadOnlyCollection<string> processes, bool master, int deltaPercent) => Queue.Add(() =>
    {
        float delta = deltaPercent / 100f;
        if (processes.Count > 0) ForEachSession(processes, (volume, _) =>
        {
            volume.GetMasterVolume(out float level);
            var context = Guid.Empty;
            volume.SetMasterVolume(Math.Clamp(level + delta, 0f, 1f), ref context);
        });
        if (master) MasterGuard.Nudge(delta);
    });

    /// <summary>
    /// Mutes the listed apps (and master) together: if any of them is audible, all get muted;
    /// if all are muted, all get unmuted. So they never end up out of step.
    /// </summary>
    public static void ToggleMuteAsync(IReadOnlyCollection<string> processes, bool master) => Queue.Add(() =>
    {
        bool anyAudible = false;
        if (processes.Count > 0) ForEachSession(processes, (volume, _) =>
        {
            volume.GetMute(out int muted);
            if (muted == 0) anyAudible = true;
        });
        if (master && !MasterGuard.Muted) anyAudible = true;

        int target = anyAudible ? 1 : 0;
        if (processes.Count > 0) ForEachSession(processes, (volume, _) =>
        {
            var context = Guid.Empty;
            volume.SetMute(target, ref context);
        });
        if (master) MasterGuard.SetMute(target != 0);
    });

    // ---- master volume guard ----

    /// <summary>
    /// Owns the Windows master volume while a knob is in use. On recent Windows builds the
    /// knob's volume reports are handled by Windows itself and never reach a keyboard hook,
    /// so Windows moves the master volume on every click. The guard remembers the "real"
    /// level and puts it back whenever someone else changes it during knob activity.
    /// VolKnob's own changes (target "Windows volume") go through it and are kept.
    /// </summary>
    public static class MasterGuard
    {
        private static readonly Guid Ours = new("6B8B5E8A-4C1D-4E7A-9B3F-0F5A2D7C1E11");
        private static readonly object Lock = new();
        private static IAudioEndpointVolume? _endpoint;
        private static MasterVolumeCallback? _callback;
        private static IntPtr _callbackPtr;
        private static long _boundAt = long.MinValue / 2;

        private static float _level = -1, _prevLevel = -1;
        private static bool _muted, _prevMuted;
        private static long _changedAt = long.MinValue / 2;  // last change by someone else, outside knob activity
        private static long _protectUntil = long.MinValue / 2;
        private const long ProtectMs = 700;  // knob activity → revert foreign changes for this long
        private const long EarlyMs = 300;    // a foreign change this soon BEFORE knob input was the knob too

        public static bool Muted { get { lock (Lock) return _muted; } }

        /// <summary>Attach early, so the very first knob click is already covered.</summary>
        public static void Start() => Queue.Add(Bind);

        /// <summary>Called on knob activity (UI thread): keep the master volume where it is.</summary>
        public static void Protect()
        {
            long now = Environment.TickCount64;
            bool revert;
            lock (Lock)
            {
                revert = now - _changedAt < EarlyMs && _prevLevel >= 0;
                if (revert) { _level = _prevLevel; _muted = _prevMuted; _changedAt = long.MinValue / 2; }
                _protectUntil = now + ProtectMs;
            }
            Queue.Add(() => { Bind(); if (revert) Apply(); });
        }

        /// <summary>Mixer thread: our own step on the master volume.</summary>
        public static void Nudge(float delta)
        {
            Bind();
            lock (Lock)
            {
                if (_level < 0) return;
                _level = Math.Clamp(_level + delta, 0f, 1f);
            }
            Apply();
        }

        public static void SetMute(bool muted)
        {
            Bind();
            lock (Lock) _muted = muted;
            Apply();
        }

        private static void Apply()
        {
            float level; bool muted;
            lock (Lock) { level = _level; muted = _muted; }
            if (level < 0 || _endpoint == null) return;
            try
            {
                var context = Ours;
                _endpoint.SetMasterVolumeLevelScalar(level, ref context);
                context = Ours;
                _endpoint.SetMute(muted ? 1 : 0, ref context);
            }
            catch (Exception ex) { Log.Write("Master guard error: " + ex.Message); }
        }

        /// <summary>Mixer thread: (re)attach to the current default output device every few seconds.</summary>
        private static void Bind()
        {
            long now = Environment.TickCount64;
            if (_endpoint != null && now - _boundAt < 30_000) return;
            _boundAt = now;
            try
            {
                Unbind();
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                try
                {
                    if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, 1, out var device) != 0) return;
                    try
                    {
                        var iid = typeof(IAudioEndpointVolume).GUID;
                        if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object epObj) != 0) return;
                        var ep = (IAudioEndpointVolume)epObj;
                        ep.GetMasterVolumeLevelScalar(out float level);
                        ep.GetMute(out int muted);
                        lock (Lock)
                        {
                            bool keep = Environment.TickCount64 < _protectUntil && _level >= 0;
                            if (!keep) { _level = level; _muted = muted != 0; }
                        }
                        _callback = new MasterVolumeCallback(OnChanged);
                        _callbackPtr = Marshal.GetComInterfaceForObject(_callback, typeof(IAudioEndpointVolumeCallback));
                        ep.RegisterControlChangeNotify(_callbackPtr);
                        _endpoint = ep;
                    }
                    finally { Marshal.ReleaseComObject(device); }
                }
                finally { Marshal.ReleaseComObject(enumerator); }
            }
            catch (Exception ex) { Log.Write("Master guard bind error: " + ex.Message); }
        }

        private static void Unbind()
        {
            if (_endpoint == null) return;
            try { _endpoint.UnregisterControlChangeNotify(_callbackPtr); } catch { }
            if (_callbackPtr != IntPtr.Zero) Marshal.Release(_callbackPtr);
            Marshal.ReleaseComObject(_endpoint);
            _endpoint = null;
            _callbackPtr = IntPtr.Zero;
            _callback = null;
        }

        /// <summary>Any thread (COM): the master volume or mute changed.</summary>
        private static void OnChanged(Guid context, bool muted, float level)
        {
            if (context == Ours) return;
            long now = Environment.TickCount64;
            bool revert = false;
            lock (Lock)
            {
                if (now < _protectUntil && _level >= 0)
                {
                    revert = Math.Abs(level - _level) > 0.001f || muted != _muted;
                }
                else
                {
                    _prevLevel = _level; _prevMuted = _muted;
                    _level = level; _muted = muted;
                    _changedAt = now;
                }
            }
            if (revert) Queue.Add(Apply);
        }
    }

    private static void WithMaster(Action<IAudioEndpointVolume> apply)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, 1 /* eMultimedia */, out var device) != 0) return;
            try
            {
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object epObj) != 0) return;
                try { apply((IAudioEndpointVolume)epObj); }
                finally { Marshal.ReleaseComObject(epObj); }
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        catch (Exception ex) { Log.Write("Mixer error: " + ex.Message); }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    private const uint DEVICE_STATE_ACTIVE = 1;
    private const uint CLSCTX_ALL = 23;
    private const int AudioSessionStateExpired = 2;

    /// <summary>Apps currently in the mixer (one entry per process name) and the master volume.</summary>
    public static (List<MixerApp> Apps, float? Master, bool MasterMuted) Snapshot()
    {
        var apps = new Dictionary<string, MixerApp>(StringComparer.OrdinalIgnoreCase);
        ForEachSession(null, (volume, info) =>
        {
            if (apps.ContainsKey(info.Name)) return;
            volume.GetMasterVolume(out float level);
            volume.GetMute(out int muted);
            apps[info.Name] = new MixerApp(info.Name, info.Display, info.Path, level, muted != 0);
        });

        float? master = null;
        bool masterMuted = false;
        WithMaster(ep =>
        {
            ep.GetMasterVolumeLevelScalar(out float level);
            ep.GetMute(out int muted);
            master = level;
            masterMuted = muted != 0;
        });

        return (apps.Values.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList(), master, masterMuted);
    }

    private readonly record struct ProcessInfo(string Name, string Display, string? Path);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (ProcessInfo Info, DateTime Started)> ProcessCache = new();

    private static ProcessInfo? GetProcessInfo(uint pid)
    {
        if (pid == 0) return null; // system sounds
        try
        {
            using var process = Process.GetProcessById((int)pid);
            DateTime started = default;
            try { started = process.StartTime; } catch { }
            if (ProcessCache.TryGetValue(pid, out var cached) && cached.Started == started) return cached.Info;

            string name = process.ProcessName;
            string? path = QueryPath(pid);
            string display = name;
            if (path != null)
            {
                try
                {
                    string? description = FileVersionInfo.GetVersionInfo(path).FileDescription;
                    if (!string.IsNullOrWhiteSpace(description)) display = description.Trim();
                }
                catch { }
            }
            var info = new ProcessInfo(name, display, path);
            ProcessCache[pid] = (info, started);
            return info;
        }
        catch { return null; }
    }

    private static string? QueryPath(uint pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    /// <param name="processes">Process names to match, or null for every app session.</param>
    private static bool ForEachSession(IReadOnlyCollection<string>? processes, Action<ISimpleAudioVolume, ProcessInfo> apply)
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
                    try { found |= ApplyOnDevice(device, processes, apply); }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(devices); }
        }
        catch (Exception ex) { Log.Write("Mixer error: " + ex.Message); }
        finally { Marshal.ReleaseComObject(enumerator); }
        return found;
    }

    private static bool ApplyOnDevice(IMMDevice device, IReadOnlyCollection<string>? processes, Action<ISimpleAudioVolume, ProcessInfo> apply)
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
                        var control = (IAudioSessionControl2)session;
                        control.GetState(out int state);
                        if (state == AudioSessionStateExpired) continue;
                        control.GetProcessId(out uint pid);
                        if (GetProcessInfo(pid) is not { } info) continue;
                        if (processes != null && !processes.Contains(info.Name, StringComparer.OrdinalIgnoreCase)) continue;
                        apply((ISimpleAudioVolume)session, info);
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

    // ---- Core Audio COM interop (only the methods we need, in vtable order) ----

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    private enum EDataFlow { Render = 0, Capture = 1, All = 2 }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute(int mute, ref Guid context);
        [PreserveSig] int GetMute(out int mute);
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

/// <summary>COM callback for master volume changes (must be public to be visible to COM).</summary>
[Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), ComVisible(true)]
public interface IAudioEndpointVolumeCallback
{
    [PreserveSig] int OnNotify(IntPtr data);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class MasterVolumeCallback : IAudioEndpointVolumeCallback
{
    private readonly Action<Guid, bool, float> _changed;
    internal MasterVolumeCallback(Action<Guid, bool, float> changed) => _changed = changed;

    public int OnNotify(IntPtr data)
    {
        try
        {
            // AUDIO_VOLUME_NOTIFICATION_DATA: GUID context; BOOL muted; float master; ...
            var context = Marshal.PtrToStructure<Guid>(data);
            bool muted = Marshal.ReadInt32(data, 16) != 0;
            float level = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, 20));
            _changed(context, muted, level);
        }
        catch { }
        return 0;
    }
}
