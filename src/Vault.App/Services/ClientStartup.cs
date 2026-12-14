using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;

namespace Vault.App.Services;

/// <summary>
/// Phase 121: a client starts by itself at sign-in. Pairing writes "The Movie Vault.lnk" in the user's Startup folder
/// (the master launcher of this installed copy, minimized); leaving client mode or being removed on the server deletes
/// it. Only an installed copy (with "The Movie Vault Master.exe" in its master folder) gets one, never a dev build.
/// </summary>
public static class ClientStartup
{
    public const string ShortcutName = "The Movie Vault.lnk";
    public const string LauncherName = "The Movie Vault Master.exe";

    public static string ShortcutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), ShortcutName);

    /// <summary>This computer's model ("Laptop X1"), for a name the server already has; empty when unknown.</summary>
    public static string ComputerModel()
    {
        try
        {
            using RegistryKey? bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            string model = (bios?.GetValue("SystemProductName") as string ?? "").Trim();
            return model is "System Product Name" or "To be filled by O.E.M." or "Default string" ? "" : model;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "";
        }
    }

    /// <summary>Writes the Startup shortcut for the installed copy in <paramref name="masterRoot"/>. False when there is none.</summary>
    public static bool Enable(string masterRoot)
    {
        string launcher = Path.Combine(masterRoot, LauncherName);
        if (!File.Exists(launcher))
            return false;
        try
        {
            var link = (IShellLinkW)new ShellLink();
            link.SetPath(launcher);
            link.SetArguments("--minimized");
            link.SetWorkingDirectory(masterRoot);
            link.SetDescription("The Movie Vault: shows the vaults of the computer it is connected to");
            Directory.CreateDirectory(Path.GetDirectoryName(ShortcutPath)!);
            ((IPersistFile)link).Save(ShortcutPath, true);
            Marshal.FinalReleaseComObject(link);
            return true;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            return false;
        }
    }

    /// <summary>Deletes the Startup shortcut, if this app wrote one.</summary>
    public static void Disable()
    {
        try
        {
            File.Delete(ShortcutPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int maxPath, IntPtr findData, int flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder dir, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder args, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder iconPath, int maxPath, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relPath, int reserved);
        void Resolve(IntPtr hwnd, int flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
