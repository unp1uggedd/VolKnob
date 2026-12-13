using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VolKnob;

/// <summary>
/// Low-level keyboard hook that swallows Volume Up/Down/Mute so Windows does not change
/// the system volume. Keys that turn out NOT to come from the knob are re-sent by
/// <see cref="Inject"/> with a marker, and the hook lets those through.
///
/// The hook runs on its own high-priority thread that does nothing else: Windows skips a
/// low-level hook that doesn't answer within LowLevelHooksTimeout (~300 ms), and then the
/// key would reach Windows anyway. Decisions are posted to the UI thread.
/// </summary>
internal sealed class VolumeKeyHook : IDisposable
{
    private static readonly UIntPtr Marker = (UIntPtr)0x564B4E42; // "VKNB"
    private const uint WM_QUIT = 0x0012;
    private const uint WM_REINSTALL = 0x8001; // WM_APP + 1, handled on the hook thread

    private readonly Native.LowLevelKeyboardProc _proc; // keep the delegate alive
    private readonly SynchronizationContext _ui;
    private readonly Thread _thread;
    private uint _threadId;
    private IntPtr _hook;
    private readonly bool[] _blocked = new bool[3]; // down, mute, up

    /// <summary>When false, all keys pass through untouched (Pause).</summary>
    public volatile bool Enabled = true;

    /// <summary>Raised on the UI thread for each swallowed physical key press (Native.Action*).</summary>
    public Action<int>? VolumeKeyDown;

    public VolumeKeyHook()
    {
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Create on the UI thread");
        _proc = Callback;
        Exception? error = null;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero) error = new Win32Exception();
            ready.Set();
            if (error != null) return;
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero && msg.message == WM_REINSTALL)
                {
                    Native.UnhookWindowsHookEx(_hook);
                    _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
                    Array.Clear(_blocked);
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            Native.UnhookWindowsHookEx(_hook);
        })
        {
            IsBackground = true,
            Name = "VolKnob keyboard hook",
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();
        ready.Wait();
        if (error != null) throw error;
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && Enabled)
        {
            var key = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            int action = Native.ActionFromVk(key.vkCode);
            if (action != int.MinValue && key.dwExtraInfo != Marker)
            {
                int slot = action + 1; // -1/0/1 -> 0/1/2
                int msg = (int)wParam;
                if (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)
                {
                    _blocked[slot] = true;
                    _ui.Post(_ => VolumeKeyDown?.Invoke(action), null);
                    return 1;
                }
                if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP)
                {
                    bool block = _blocked[slot];
                    _blocked[slot] = false;
                    if (block) return 1;
                }
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Installs the hook again. Windows silently removes a low-level hook that timed out
    /// (easy to hit while the PC is still loading after boot), and never tells the app.
    /// </summary>
    public void Reinstall()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_REINSTALL, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Re-sends a key press so Windows handles it normally (system volume + flyout).</summary>
    public static void Inject(int action)
    {
        ushort vk = Native.VkFromAction(action);
        var inputs = new[]
        {
            MakeKey(vk, Native.KEYEVENTF_EXTENDEDKEY),
            MakeKey(vk, Native.KEYEVENTF_EXTENDEDKEY | Native.KEYEVENTF_KEYUP),
        };
        Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
    }

    private static Native.INPUT MakeKey(ushort vk, uint flags) => new()
    {
        type = Native.INPUT_KEYBOARD,
        u = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, dwFlags = flags, dwExtraInfo = Marker } },
    };

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
        _threadId = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int ptX, ptY;
    }

    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
