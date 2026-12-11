using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ScreenSwitcher;

/// <summary>
/// Scene editor window: the renderer/ page in WebView2, served from https://screen-switcher.local/
/// (embedded files, or the repository's files in development). window.api is injected below and
/// talks to App.Handle through WebView2 messages.
/// </summary>
sealed class MainForm : Form
{
    const string Host = "screen-switcher.local";
    const string Origin = "https://" + Host + "/";

    readonly App app;
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x11, 0x11, 0x13) };

    // Same API as the former Electron preload: promises for the calls, callbacks for the pushed events.
    const string Bridge = """
        (() => {
          const wv = window.chrome && window.chrome.webview;
          if (!wv || location.origin !== 'https://screen-switcher.local') return;
          const pending = new Map();
          const listeners = { state: [], hardware: [] };
          let seq = 0;
          wv.addEventListener('message', (e) => {
            const m = e.data;
            if (m.event) { (listeners[m.event] || []).forEach((cb) => cb(m.data)); return; }
            const p = pending.get(m.id);
            if (!p) return;
            pending.delete(m.id);
            m.ok ? p.resolve(m.result) : p.reject(new Error(m.error));
          });
          const call = (cmd, ...args) => new Promise((resolve, reject) => {
            const id = ++seq;
            pending.set(id, { resolve, reject });
            wv.postMessage({ id, cmd, args: args.map((a) => (a === undefined ? null : a)) });
          });
          window.api = {
            state: () => call('state'),
            hardware: () => call('hardware'),
            apply: (id) => call('apply', id),
            save: (patch) => call('save', patch),
            autostart: (on) => call('autostart', on),
            capture: (on) => call('capture', on),
            sceneCommand: (name) => call('scene-command', name),
            copy: (text) => call('copy', text),
            testInput: (ref, value) => call('test-input', ref, value),
            probe: (ref, value, waitMs) => call('ddc-probe', ref, value, waitMs),
            saveInputProfile: (model, profile) => call('save-input-profile', model, profile),
            windowOnMonitor: (mon) => call('window-on-monitor', mon),
            windowMoveAway: (mon) => call('window-move-away', mon),
            windowTheme: (dark, pref) => call('window-theme', dark, pref),
            onState: (cb) => listeners.state.push(cb),
            onHardware: (cb) => listeners.hardware.push(cb),
          };
        })();
        """;

    public MainForm(App app)
    {
        this.app = app;
        Text = AppInfo.Name;
        Icon = App.LoadIcon(new Size(32, 32));
        BackColor = Color.FromArgb(0x11, 0x11, 0x13);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        var scale = DeviceDpi / 96.0;
        Size = new Size((int)(1240 * scale), (int)(800 * scale));
        MinimumSize = new Size((int)(1180 * scale), (int)(600 * scale));
        Controls.Add(web);
        _ = InitWeb();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetDark(dark);
    }

    bool dark = true;
    /// <summary>Title bar and background in the page's theme (dark or light), sent by the page.</summary>
    public void SetDark(bool on)
    {
        dark = on;
        var bg = on ? Color.FromArgb(0x11, 0x11, 0x13) : Color.FromArgb(0xf3, 0xf3, 0xf5);
        BackColor = bg;
        web.DefaultBackgroundColor = bg;
        if (!IsHandleCreated) return;
        var v = on ? 1 : 0;
        DwmSetWindowAttribute(Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref v, sizeof(int));
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    async Task InitWeb()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppInfo.LocalData, "WebView2"));
            await web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Log.Info("webview", ex.ToString());
            MessageBox.Show(this, "WebView2: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var core = web.CoreWebView2;
        var s = core.Settings;
        s.AreDefaultContextMenusEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsStatusBarEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = true;   // F5 / Ctrl+R reload the page
#if !DEBUG
        s.AreDevToolsEnabled = false;
#endif
        core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnResource;
        core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.WebMessageReceived += OnMessage;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(Bridge);
        core.Navigate(Origin + "renderer/index.html");
    }

    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".ico"] = "image/x-icon", [".json"] = "application/json",
        [".woff2"] = "font/woff2",
    };

    void OnResource(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var path = Uri.UnescapeDataString(new Uri(e.Request.Uri).AbsolutePath);
        var stream = AppInfo.OpenWebFile(path);
        var env = web.CoreWebView2.Environment;
        if (stream == null) { e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", ""); return; }
        var type = Types.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream");
        e.Response = env.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {type}\r\nCache-Control: no-store");
    }

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) return;
        JsonNode? id = null;
        var reply = new JsonObject();
        try
        {
            var msg = JsonNode.Parse(e.WebMessageAsJson) as JsonObject ?? throw new Exception("bad message");
            id = msg["id"]?.DeepClone();
            var cmd = msg["cmd"]!.GetValue<string>();
            var args = msg["args"] as JsonArray ?? new JsonArray();
            var result = await app.Handle(cmd, args, this);
            reply["ok"] = true;
            reply["result"] = result;
        }
        catch (Exception ex)
        {
            Log.Info("ipc", ex.Message);
            reply["ok"] = false;
            reply["error"] = ex.Message;
        }
        reply["id"] = id;
        Post(reply);
    }

    void Post(JsonObject msg)
    {
        if (IsDisposed || web.CoreWebView2 == null) return;
        web.CoreWebView2.PostWebMessageAsJson(msg.ToJsonString(AppInfo.JsonCompact));
    }

    /// <summary>Event pushed to the page (onState / onHardware).</summary>
    public void Send(string ev, JsonNode? data) => Post(new JsonObject { ["event"] = ev, ["data"] = data });

    /// <summary>Moves the window to a display other than the given one (input wizard). Physical pixels.</summary>
    public bool MoveAwayFrom(Rectangle mon)
    {
        var target = Screen.AllScreens.FirstOrDefault(sc => !sc.Bounds.IntersectsWith(mon));
        if (target == null) return false;
        if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
        var wa = target.WorkingArea;
        int w = Math.Min(Width, wa.Width), h = Math.Min(Height, wa.Height);
        Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
        return true;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        web.Dispose();   // closed = released: only the tray icon stays in memory
        base.OnFormClosed(e);
    }
}
