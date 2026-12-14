using System.Diagnostics;
using System.Runtime.InteropServices;
using Vault.Library;

namespace Vault.App.Services;

/// <summary>
/// XInput, read only for what Windows.Gaming.Input does not give: the Guide button (XInputGetStateEx, ordinal 100 of
/// xinput1_4.dll, as LaunchME reads it) and a wireless controller's battery. Every call fails quietly.
/// </summary>
internal static class XInput
{
    private const ushort GuideBit = 0x0400;

    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public uint PacketNumber;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Battery
    {
        public byte Type, Level;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint GetStateEx(uint slot, out State state);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
    private static extern uint GetBatteryInformation(uint slot, byte deviceType, out Battery battery);

    private static bool s_broken;

    /// <summary>True when any controller holds Guide.</summary>
    public static bool GuideHeld()
    {
        if (s_broken)
            return false;
        try
        {
            for (uint slot = 0; slot < 4; slot++)
            {
                if (GetStateEx(slot, out State state) == 0 && (state.Buttons & GuideBit) != 0)
                    return true;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            s_broken = true;
        }
        return false;
    }

    /// <summary>The first wireless controller's battery, 0 (empty) to 3 (full); null when wired, unknown or none.</summary>
    public static int? BatteryLevel()
    {
        if (s_broken)
            return null;
        try
        {
            for (uint slot = 0; slot < 4; slot++)
            {
                if (GetBatteryInformation(slot, 0, out Battery b) != 0)
                    continue;
                // 0 disconnected, 1 wired, 0xFF unknown; 2 alkaline and 3 NiMH are wireless.
                if (b.Type is 2 or 3)
                    return Math.Clamp((int)b.Level, 0, 3);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            s_broken = true;
        }
        return null;
    }
}

/// <summary>
/// The system volume of the default playback device, through Core Audio's IAudioEndpointVolume (what the Windows
/// volume flyout changes). Over a Sunshine stream that is the sound the stream carries. Null or false on failure.
/// </summary>
internal static class SystemVolume
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object endpoint);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float levelDb, ref Guid context);
        int SetMasterVolumeLevelScalar(float level, ref Guid context);
        int GetMasterVolumeLevel(out float levelDb);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        int GetChannelVolumeLevel(uint channel, out float levelDb);
        int GetChannelVolumeLevelScalar(uint channel, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    private static T? With<T>(Func<IAudioEndpointVolume, T> use)
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out IMMDevice device) != 0)
                return default;
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out object endpoint) != 0)
                return default;
            return use((IAudioEndpointVolume)endpoint);
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        {
            return default;
        }
    }

    /// <summary>The volume, 0–100, and whether it is muted; null when there is no playback device.</summary>
    public static (int Volume, bool Muted)? Get() => With<(int, bool)?>(v =>
    {
        v.GetMasterVolumeLevelScalar(out float level);
        v.GetMute(out bool muted);
        return ((int)Math.Round(level * 100), muted);
    });

    public static bool Set(int volume) => With(v =>
    {
        Guid none = Guid.Empty;
        v.SetMasterVolumeLevelScalar(Math.Clamp(volume, 0, 100) / 100f, ref none);
        if (volume > 0)
            v.SetMute(false, ref none); // turning it up unmutes, as the Windows flyout does
        return true;
    });

    public static bool SetMute(bool mute) => With(v =>
    {
        Guid none = Guid.Empty;
        v.SetMute(mute, ref none);
        return true;
    });
}

/// <summary>Turns the PC's screens off (they wake on any input) and finds out whether a Sunshine stream runs.</summary>
internal static class ScreenPower
{
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private const uint WmSysCommand = 0x0112;
    private const int ScMonitorPower = 0xF170;

    /// <summary>Asks Windows to turn the screens off (monitor power 2). Posted to the app's window, so it never blocks.</summary>
    public static void Off(IntPtr hwnd) => PostMessage(hwnd, WmSysCommand, ScMonitorPower, 2);

    /// <summary>Turns them back on: monitor power -1, and a display-required nudge for screens that ignore that.</summary>
    public static void On(IntPtr hwnd)
    {
        PostMessage(hwnd, WmSysCommand, ScMonitorPower, -1);
        SetThreadExecutionState(0x00000002 /* ES_DISPLAY_REQUIRED */);
    }

    /// <summary>Whether a Sunshine (or Apollo) stream runs now: the host's process, then its log.</summary>
    public static SunshineStream.State Stream()
    {
        bool running = false;
        foreach (string name in SunshineStream.ProcessNames)
        {
            Process[] found = Process.GetProcessesByName(name);
            running |= found.Length > 0;
            foreach (Process p in found)
                p.Dispose();
        }
        if (!running)
            return SunshineStream.State.None;
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string log in SunshineStream.LogPaths(programFiles))
        {
            if (TailOf(log) is { } text)
                return SunshineStream.From(true, text);
        }
        return SunshineStream.From(true, null);
    }

    /// <summary>The last 256 KB of a log Sunshine is still writing, or null.</summary>
    private static string? TailOf(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - 256 * 1024), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
