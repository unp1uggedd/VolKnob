using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VolKnob;

/// <summary>
/// Low-level keyboard hook that swallows Volume Up/Down so Windows does not change
/// the system volume. Keys that turn out NOT to come from the knob are re-sent by
/// <see cref="Inject"/> with a marker, and the hook lets those through.
/// </summary>
internal sealed class VolumeKeyHook : IDisposable
{
    private static readonly UIntPtr Marker = (UIntPtr)0x564B4E42; // "VKNB"

    private readonly Native.LowLevelKeyboardProc _proc; // keep the delegate alive
    private IntPtr _hook;
    private bool _upBlocked, _downBlocked;

    /// <summary>Called for each physical volume key press; return true to swallow it.</summary>
    public Func<int, bool>? OnVolumeKeyDown;

    public VolumeKeyHook()
    {
        _proc = Callback;
        _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) throw new Win32Exception();
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var key = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            bool isUp = key.vkCode == Native.VK_VOLUME_UP;
            bool isDown = key.vkCode == Native.VK_VOLUME_DOWN;
            if ((isUp || isDown) && key.dwExtraInfo != Marker)
            {
                int msg = (int)wParam;
                if (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)
                {
                    bool block = false;
                    try { block = OnVolumeKeyDown?.Invoke(isUp ? 1 : -1) ?? false; }
                    catch (Exception ex) { Log.Write("Hook error: " + ex.Message); }
                    if (isUp) _upBlocked = block; else _downBlocked = block;
                    if (block) return 1;
                }
                else if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP)
                {
                    bool block = isUp ? _upBlocked : _downBlocked;
                    if (isUp) _upBlocked = false; else _downBlocked = false;
                    if (block) return 1;
                }
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>Re-sends a volume key press so Windows handles it normally (system volume + flyout).</summary>
    public static void Inject(int dir)
    {
        ushort vk = (ushort)(dir > 0 ? Native.VK_VOLUME_UP : Native.VK_VOLUME_DOWN);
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
        if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}
