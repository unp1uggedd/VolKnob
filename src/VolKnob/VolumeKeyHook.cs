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
    private readonly bool[] _blocked = new bool[3]; // down, mute, up

    /// <summary>Called for each physical volume/mute key press with a Native.Action*; return true to swallow it.</summary>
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
            int action = Native.ActionFromVk(key.vkCode);
            if (action != int.MinValue && key.dwExtraInfo != Marker)
            {
                int slot = action + 1; // -1/0/1 -> 0/1/2
                int msg = (int)wParam;
                if (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)
                {
                    bool block = false;
                    try { block = OnVolumeKeyDown?.Invoke(action) ?? false; }
                    catch (Exception ex) { Log.Write("Hook error: " + ex.Message); }
                    _blocked[slot] = block;
                    if (block) return 1;
                }
                else if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP)
                {
                    bool block = _blocked[slot];
                    _blocked[slot] = false;
                    if (block) return 1;
                }
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>Re-sends a volume key press so Windows handles it normally (system volume + flyout).</summary>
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
        if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}
