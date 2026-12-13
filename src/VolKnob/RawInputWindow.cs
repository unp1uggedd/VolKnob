using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace VolKnob;

/// <summary>A physical device that sent volume up/down. Key is "VID:PID" so it survives reconnects.</summary>
internal sealed record KnobDevice(string Key, string Name);

/// <summary>
/// Listens to Raw Input so we know WHICH device produced a volume up/down event.
/// Volume knobs usually report through the HID "Consumer Control" collection
/// (usages 0xE9 / 0xEA); some keyboards send them as plain keyboard keys instead.
/// </summary>
internal sealed partial class RawInputWindow : NativeWindow, IDisposable
{
    public event Action<KnobDevice, int>? VolumeTurn; // Native.ActionUp / ActionDown / ActionMute

    private sealed class DeviceInfo
    {
        public required KnobDevice Device;
        public IntPtr Preparsed;
        public HashSet<ushort> Pressed = new();
    }

    private readonly Dictionary<IntPtr, DeviceInfo> _devices = new();
    private readonly ushort[] _usageBuffer = new ushort[64];

    public RawInputWindow()
    {
        CreateHandle(new CreateParams { Caption = "VolKnob.RawInput", ExStyle = 0x80 /* WS_EX_TOOLWINDOW */ });
        var devices = new[]
        {
            new Native.RAWINPUTDEVICE { UsagePage = 0x0C, Usage = 0x01, Flags = Native.RIDEV_INPUTSINK, Target = Handle },
            new Native.RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x06, Flags = Native.RIDEV_INPUTSINK, Target = Handle },
        };
        if (!Native.RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<Native.RAWINPUTDEVICE>()))
            throw new Win32Exception();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_INPUT)
        {
            try { HandleInput(m.LParam); }
            catch (Exception ex) { Log.Write("Raw input error: " + ex.Message); }
        }
        base.WndProc(ref m);
    }

    private void HandleInput(IntPtr hRaw)
    {
        uint headerSize = (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>();
        uint size = 0;
        Native.GetRawInputData(hRaw, Native.RID_INPUT, IntPtr.Zero, ref size, headerSize);
        if (size == 0) return;

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (Native.GetRawInputData(hRaw, Native.RID_INPUT, buffer, ref size, headerSize) == uint.MaxValue) return;
            var header = Marshal.PtrToStructure<Native.RAWINPUTHEADER>(buffer);
            if (header.Device == IntPtr.Zero) return; // injected by software (including us)
            IntPtr body = buffer + (int)headerSize;

            if (header.Type == Native.RIM_TYPEKEYBOARD)
            {
                ushort flags = (ushort)Marshal.ReadInt16(body, 2);
                ushort vkey = (ushort)Marshal.ReadInt16(body, 6);
                if ((flags & Native.RI_KEY_BREAK) != 0) return;
                int action = Native.ActionFromVk(vkey);
                if (action == int.MinValue) return;
                var info = GetDevice(header.Device, needPreparsed: false);
                if (info != null) VolumeTurn?.Invoke(info.Device, action);
            }
            else if (header.Type == Native.RIM_TYPEHID)
            {
                var info = GetDevice(header.Device, needPreparsed: true);
                if (info == null || info.Preparsed == IntPtr.Zero) return;
                int reportSize = Marshal.ReadInt32(body, 0);
                int count = Marshal.ReadInt32(body, 4);
                IntPtr data = body + 8;
                for (int i = 0; i < count; i++)
                    HandleHidReport(info, data + i * reportSize, reportSize);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void HandleHidReport(DeviceInfo info, IntPtr report, int reportSize)
    {
        uint length = (uint)_usageBuffer.Length;
        int status = Native.HidP_GetUsages(Native.HidP_Input, Native.UsagePageConsumer, 0,
            _usageBuffer, ref length, info.Preparsed, report, (uint)reportSize);
        if (status != Native.HIDP_STATUS_SUCCESS) return; // e.g. a report with another report ID

        var now = new HashSet<ushort>();
        for (int i = 0; i < length; i++) now.Add(_usageBuffer[i]);

        // Any report that carries a volume/mute usage counts as knob activity, held or not:
        // some keyboards repeat the same usage without a release between fast clicks.
        foreach (ushort usage in now)
        {
            if (usage == Native.UsageVolumeUp) { VolumeTurn?.Invoke(info.Device, Native.ActionUp); break; }
            if (usage == Native.UsageVolumeDown) { VolumeTurn?.Invoke(info.Device, Native.ActionDown); break; }
            if (usage == Native.UsageMute) { VolumeTurn?.Invoke(info.Device, Native.ActionMute); break; }
        }
        info.Pressed = now;
    }

    private DeviceInfo? GetDevice(IntPtr handle, bool needPreparsed)
    {
        if (_devices.TryGetValue(handle, out var known)) return known;

        string? path = GetDeviceName(handle);
        if (path == null) return null;

        var info = new DeviceInfo { Device = new KnobDevice(MakeKey(path), DescribeDevice(path)) };
        if (needPreparsed) info.Preparsed = GetPreparsed(handle);
        _devices[handle] = info;
        Log.Write($"Device seen: {info.Device.Name} [{info.Device.Key}] {path}");
        return info;
    }

    private static string? GetDeviceName(IntPtr handle)
    {
        uint chars = 0;
        Native.GetRawInputDeviceInfo(handle, Native.RIDI_DEVICENAME, IntPtr.Zero, ref chars);
        if (chars == 0) return null;
        IntPtr buffer = Marshal.AllocHGlobal((int)chars * 2 + 2);
        try
        {
            if (Native.GetRawInputDeviceInfo(handle, Native.RIDI_DEVICENAME, buffer, ref chars) == uint.MaxValue) return null;
            return Marshal.PtrToStringUni(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static IntPtr GetPreparsed(IntPtr handle)
    {
        uint size = 0;
        Native.GetRawInputDeviceInfo(handle, Native.RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
        if (size == 0) return IntPtr.Zero;
        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        if (Native.GetRawInputDeviceInfo(handle, Native.RIDI_PREPARSEDDATA, buffer, ref size) == uint.MaxValue)
        {
            Marshal.FreeHGlobal(buffer);
            return IntPtr.Zero;
        }
        return buffer; // kept for the lifetime of the app (freed in Dispose)
    }

    // USB: "...VID_258A&PID_010C...", Bluetooth LE: "..._VID&02258a_PID&010c..."
    [GeneratedRegex(@"VID[_&](?:0[12])?([0-9A-F]{4})[&_]PID[_&]([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidPidRegex();

    private static string MakeKey(string path)
    {
        var m = VidPidRegex().Match(path);
        return m.Success ? $"{m.Groups[1].Value.ToUpperInvariant()}:{m.Groups[2].Value.ToUpperInvariant()}" : path;
    }

    private static string DescribeDevice(string path)
    {
        string name = "";
        try
        {
            using var file = Native.CreateFile(path, 0, 3 /* share read|write */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
            if (!file.IsInvalid)
            {
                string manufacturer = ReadHidString(file, Native.HidD_GetManufacturerString);
                string product = ReadHidString(file, Native.HidD_GetProductString);
                name = product.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase)
                    ? product
                    : $"{manufacturer} {product}".Trim();
            }
        }
        catch { /* name is cosmetic */ }

        if (name.Length == 0)
        {
            var m = VidPidRegex().Match(path);
            name = m.Success
                ? L.T($"Device {MakeKey(path)}", $"Устройство {MakeKey(path)}")
                : L.T("Unknown device", "Неизвестное устройство");
        }
        return name;
    }

    private static string ReadHidString(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        Func<Microsoft.Win32.SafeHandles.SafeFileHandle, byte[], uint, bool> reader)
    {
        var buffer = new byte[256];
        if (!reader(file, buffer, (uint)buffer.Length)) return "";
        return Encoding.Unicode.GetString(buffer).Split('\0')[0].Trim();
    }

    public void Dispose()
    {
        foreach (var d in _devices.Values)
            if (d.Preparsed != IntPtr.Zero) Marshal.FreeHGlobal(d.Preparsed);
        _devices.Clear();
        DestroyHandle();
    }
}
