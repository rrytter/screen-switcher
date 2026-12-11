using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ScreenSwitcher;

/// <summary>Autostart, screenswitcher:// protocol, Start menu shortcut, AppUserModelID.</summary>
static class SystemIntegration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "Screen Switcher";
    const string OldRunName = "local.screen-switcher";   // former name (= former AppUserModelID)

    static string Quoted(string s) => "\"" + s + "\"";

    // ---- autostart: value under HKCU\…\Run
    public static bool IsAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunName) is string v && v.Contains(AppInfo.ExePath, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetAutostart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(RunName, Quoted(AppInfo.ExePath) + " --hidden");
        else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
    }

    /// <summary>Replaces the old Run entry (named after the old AppUserModelID) with the current one.</summary>
    public static void MigrateAutostart()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k?.GetValue(OldRunName) == null) return;
            k.DeleteValue(OldRunName);
            SetAutostart(true);
            Log.Info("autostart", "migrated " + OldRunName + " → " + RunName);
        }
        catch (Exception ex) { Log.Info("autostart", ex.Message); }
    }

    // ---- protocol: screenswitcher://scene/<name> opens this exe (forwarded to the running instance)
    public static void RegisterProtocol()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + AppInfo.Protocol);
            k.SetValue("", "URL:" + AppInfo.Name);
            k.SetValue("URL Protocol", "");
            using (var icon = k.CreateSubKey("DefaultIcon")) icon.SetValue("", Quoted(AppInfo.ExePath) + ",0");
            using var cmd = k.CreateSubKey(@"shell\open\command");
            var want = Quoted(AppInfo.ExePath) + " \"%1\"";
            if (cmd.GetValue("") as string != want) cmd.SetValue("", want);
        }
        catch (Exception ex) { Log.Info("protocol", ex.Message); }
    }

    // ---- AppUserModelID: groups the windows and the shortcut, and names the notifications
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static void SetAppId() => SetCurrentProcessExplicitAppUserModelID(AppInfo.AppId);

    /// <summary>Start menu shortcut to this exe, with the same AppUserModelID (updated when the exe moves).</summary>
    public static void EnsureStartMenuShortcut()
    {
        try
        {
            var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppInfo.Name + ".lnk");
            var link = (IShellLinkW)new ShellLink();
            var file = (IPersistFile)link;
            if (File.Exists(lnk))
            {
                file.Load(lnk, 0);
                var sb = new System.Text.StringBuilder(1024);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                link.GetArguments(out var args);
                var icon = new System.Text.StringBuilder(1024);
                link.GetIconLocation(icon, icon.Capacity, out _);
                if (string.Equals(sb.ToString(), AppInfo.ExePath, StringComparison.OrdinalIgnoreCase) && args == ""
                    && string.Equals(icon.ToString(), AppInfo.ExePath, StringComparison.OrdinalIgnoreCase)
                    && ReadAppId((IPropertyStore)link) == AppInfo.AppId) return;
                link = (IShellLinkW)new ShellLink();
                file = (IPersistFile)link;
            }
            link.SetPath(AppInfo.ExePath);
            link.SetArguments("");
            link.SetWorkingDirectory(Path.GetDirectoryName(AppInfo.ExePath)!);
            link.SetIconLocation(AppInfo.ExePath, 0);
            link.SetDescription(I18n.T("main.shortcutDesc"));
            var store = (IPropertyStore)link;
            var key = AppIdKey;
            var pv = new PROPVARIANT { vt = 31 /* VT_LPWSTR */, p = Marshal.StringToCoTaskMemUni(AppInfo.AppId) };
            try { store.SetValue(ref key, ref pv); store.Commit(); }
            finally { Marshal.FreeCoTaskMem(pv.p); }
            file.Save(lnk, true);
            Log.Info("shortcut", "Start menu shortcut → " + AppInfo.ExePath);
        }
        catch (Exception ex) { Log.Info("shortcut", ex.Message); }
    }

    static PROPERTYKEY AppIdKey => new() { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };   // System.AppUserModel.ID

    /// <summary>AppUserModelID stored in a loaded shortcut (null if none).</summary>
    static string? ReadAppId(IPropertyStore store)
    {
        var key = AppIdKey;
        store.GetValue(ref key, out var pv);
        try { return pv.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.p) : null; }
        finally { PropVariantClear(ref pv); }
    }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);

    // ---- foreground: a second launch lets the running instance bring its window to the front
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Called by the second instance (which owns the foreground) before forwarding its arguments.</summary>
    public static void AllowForeground() => AllowSetForegroundWindow(-1 /* ASFW_ANY */);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int cch, IntPtr fd, uint flags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder dir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArgumentsRaw([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder args, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int cch, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    static void GetArguments(this IShellLinkW link, out string args)
    {
        var sb = new System.Text.StringBuilder(1024);
        link.GetArgumentsRaw(sb, sb.Capacity);
        args = sb.ToString();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    interface IPersistFile
    {
        void GetClassID(out Guid clsid);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint i, out PROPERTYKEY key);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        void SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Explicit)]
    struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr p; [FieldOffset(16)] public IntPtr p2; }
}
