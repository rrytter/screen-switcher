using System.Runtime.InteropServices;

namespace ScreenSwitcher;

/// <summary>
/// Notification-area icon on Shell_NotifyIcon directly. WinForms' NotifyIcon cannot send a silent
/// notification (NIIF_NOSOUND) nor one with the app's large icon: the Electron app's notifications
/// were silent and carried the app icon. Left click = Click, right click = the context menu.
/// </summary>
sealed class TrayIcon : NativeWindow, IDisposable
{
    const int WM_USER = 0x0400, CallbackMessage = WM_USER + 1;
    const int WM_CONTEXTMENU = 0x007B, NIN_SELECT = WM_USER, NIN_KEYSELECT = WM_USER + 1;
    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    const int NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    const int NIIF_ERROR = 0x03, NIIF_USER = 0x04, NIIF_NOSOUND = 0x10, NIIF_LARGE_ICON = 0x20, NIIF_RESPECT_QUIET_TIME = 0x80;
    const int NOTIFYICON_VERSION_4 = 4;
    const uint Id = 1;

    static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    readonly Icon icon;
    readonly Icon largeIcon;
    string tip = "";
    bool added;

    public event EventHandler? Click;
    public ContextMenuStrip? ContextMenuStrip { get; set; }

    public TrayIcon(Icon icon, Icon largeIcon, string text)
    {
        this.icon = icon;
        this.largeIcon = largeIcon;
        tip = text;
        CreateHandle(new CreateParams());   // hidden top-level window: receives the icon's messages and TaskbarCreated
        Add();
    }

    /// <summary>Tooltip (127 characters at most).</summary>
    public string Text
    {
        get => tip;
        set
        {
            tip = value.Length > 127 ? value[..127] : value;
            var d = Data(NIF_TIP | NIF_SHOWTIP);
            Shell_NotifyIcon(NIM_MODIFY, ref d);
        }
    }

    /// <summary>Silent notification with the app's icon (error icon when <paramref name="error"/>).</summary>
    public void Notify(string title, string body, bool error)
    {
        var d = Data(NIF_INFO);
        d.szInfoTitle = title.Length > 63 ? title[..63] : title;
        d.szInfo = body.Length == 0 ? " " : body.Length > 255 ? body[..255] : body;
        d.dwInfoFlags = NIIF_NOSOUND | NIIF_RESPECT_QUIET_TIME | (error ? NIIF_ERROR : NIIF_USER | NIIF_LARGE_ICON);
        d.hBalloonIcon = error ? IntPtr.Zero : largeIcon.Handle;
        if (!Shell_NotifyIcon(NIM_MODIFY, ref d)) Log.Info("tray", "notification failed");
    }

    void Add()
    {
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        added = Shell_NotifyIcon(NIM_ADD, ref d);
        if (!added) { Log.Info("tray", "icon not added (Explorer not ready?)"); return; }
        d.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIcon(NIM_SETVERSION, ref d);
    }

    NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = Handle, uID = Id, uFlags = flags,
        uCallbackMessage = CallbackMessage, hIcon = icon.Handle, szTip = tip, szInfo = "", szInfoTitle = "",
    };

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == CallbackMessage)
        {
            // NOTIFYICON_VERSION_4: the event is in LOWORD(lParam); a left click ends with NIN_SELECT
            // (after WM_LBUTTONUP, which is therefore not handled)
            switch ((int)((long)m.LParam & 0xFFFF))
            {
                case NIN_SELECT: case NIN_KEYSELECT:
                    Click?.Invoke(this, EventArgs.Empty);
                    break;
                case WM_CONTEXTMENU:
                    ShowMenu();
                    break;
            }
            return;
        }
        // Explorer restarted: the icon must be added again
        if (m.Msg == TaskbarCreated) { added = false; Add(); return; }
        base.WndProc(ref m);
    }

    void ShowMenu()
    {
        if (ContextMenuStrip == null) return;
        // without this, the menu does not close when clicking elsewhere
        SetForegroundWindow(Handle);
        // open towards the middle of the screen, away from the taskbar wherever it is
        var p = Cursor.Position;
        var area = Screen.FromPoint(p).Bounds;
        var up = p.Y > area.Top + area.Height / 2;
        var left = p.X > area.Left + area.Width / 2;
        ContextMenuStrip.Show(p, up ? (left ? ToolStripDropDownDirection.AboveLeft : ToolStripDropDownDirection.AboveRight)
                                    : (left ? ToolStripDropDownDirection.BelowLeft : ToolStripDropDownDirection.BelowRight));
    }

    public void Dispose()
    {
        if (added)
        {
            var d = Data(0);
            Shell_NotifyIcon(NIM_DELETE, ref d);
            added = false;
        }
        DestroyHandle();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;   // union with uTimeout
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
}
