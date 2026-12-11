using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScreenSwitcher;

/// <summary>
/// The application: config, scenes, tray icon, global shortcuts, editor window and the UI's calls
/// (same channels as the former Electron preload: state, hardware, apply, save…).
/// Everything runs on the UI thread; Windows calls go through NativeService (background, serialized).
/// </summary>
sealed class App : IDisposable
{
    readonly TrayIcon tray;
    readonly Hotkeys hotkeys = new();
    MainForm? window;

    JsonObject config = new()
    {
        ["scenes"] = new JsonArray(), ["monitorNames"] = new JsonObject(),
        ["settings"] = new JsonObject { ["notify"] = true }, ["lastSceneId"] = null,
    };
    readonly Dictionary<string, string> shortcutStatus = new();   // sceneId → ok | conflict | invalid | duplicate
    Hardware? hardware;
    bool applying;

    static string ConfigPath => Path.Combine(AppInfo.UserData, "config.json");

    JsonArray Scenes => (JsonArray)(config["scenes"] ??= new JsonArray());
    JsonObject Settings => (JsonObject)(config["settings"] ??= new JsonObject());
    JsonObject Obj(string key) => config[key] as JsonObject ?? (JsonObject)(config[key] = new JsonObject());

    public App()
    {
        tray = new TrayIcon(LoadIcon(SystemInformation.SmallIconSize), LoadIcon(SystemInformation.IconSize), AppInfo.Name);
        tray.Click += (_, _) => ShowWindow();
    }

    public static Icon LoadIcon(Size size)
    {
        using var s = AppInfo.OpenWebFile("assets/icon.ico")!;
        return new Icon(s, size);
    }

    // ---------------------------------------------------------------- startup
    public async void Start(string[] args)
    {
        var hadConfig = LoadConfig();
        ApplyLang();
        // Windows accent color changed: the page re-reads it from the state
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemIntegration.EnsureStartMenuShortcut();
        SystemIntegration.MigrateAutostart();
        SystemIntegration.RegisterProtocol();
        try
        {
            SetHardware(await NativeService.List(false));
            if (!hadConfig) { SeedScenes(hardware!); SaveConfig(); }
        }
        catch (Exception ex) { Notify(AppInfo.Name, I18n.T("main.helperFail", ("msg", ex.Message)), true); }
        RegisterShortcuts();
        RefreshTray();
        var scene = SceneFromArgs(args);
        if (scene != null) ApplySceneByName(scene);
        else if (!args.Contains("--hidden")) ShowWindow();
    }

    /// <summary>Arguments forwarded by a second instance (shortcut, protocol link, --scene).</summary>
    public void OnSecondInstance(string[] args)
    {
        var scene = SceneFromArgs(args);
        if (scene != null) ApplySceneByName(scene); else ShowWindow();
    }

    // ---------------------------------------------------------------- config
    bool LoadConfig()
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(ConfigPath, Encoding.UTF8)) is not JsonObject c) return false;
            var settings = (JsonObject)Settings.DeepClone();
            foreach (var (k, v) in c) config[k] = v?.DeepClone();
            if (c["settings"] is JsonObject cs) foreach (var (k, v) in cs) settings[k] = v?.DeepClone();
            config["settings"] = settings;
            return true;
        }
        catch { return false; }
    }

    void SaveConfig()
    {
        Directory.CreateDirectory(AppInfo.UserData);
        File.WriteAllText(ConfigPath, config.ToJsonString(AppInfo.Json), new UTF8Encoding(false));
    }

    static string Uid() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>Language: "language" setting (system / en / fr); "system" = Windows language (English if unsupported).</summary>
    void ApplyLang()
    {
        var l = Settings["language"]?.GetValue<string>();
        I18n.SetLang(l is { Length: > 0 } && l != "system" ? l : I18n.SystemLang);
    }

    /// <summary>Default scenes built from the hardware detected on first launch.</summary>
    void SeedScenes(Hardware hw)
    {
        var acers = hw.monitors.Where(m => m.model?.StartsWith("ACR") == true).OrderBy(m => m.x).ToList();
        var pj = hw.monitors.FirstOrDefault(m => m.model?.StartsWith("BNQ") == true);
        AudioDevice? Audio(string needle) => hw.audio.FirstOrDefault(a => a.name?.Contains(needle) == true);
        JsonObject AudioRef(AudioDevice? a) => a == null ? null! : new JsonObject { ["id"] = a.id, ["name"] = a.name };
        var names = Obj("monitorNames");
        var scenes = new JsonArray();
        if (acers.Count >= 2)
        {
            var (l, r) = (acers[0], acers[1]);
            names[l.hwId] = I18n.T("seed.leftAcer");
            names[r.hwId] = I18n.T("seed.rightAcer");
            JsonObject Inp(Monitor m, int v) => new() { ["hwId"] = m.hwId, ["device"] = m.device, ["value"] = v };
            // Acer ED270U P: non-standard codes — 0x11 = DisplayPort, 0x0F = HDMI 2 port (see src/profiles.js)
            scenes.Add(new JsonObject { ["id"] = Uid(), ["name"] = "PC", ["shortcut"] = "Control+Alt+F1", ["inputs"] = new JsonArray(Inp(l, 0x11), Inp(r, 0x11)) });
            scenes.Add(new JsonObject { ["id"] = Uid(), ["name"] = "Laptop", ["shortcut"] = "Control+Alt+F2", ["inputs"] = new JsonArray(Inp(l, 0x0f), Inp(r, 0x0f)) });
        }
        if (pj != null && acers.Count > 0)
        {
            names[pj.hwId] = I18n.T("seed.benq");
            JsonArray PjDisplay(bool on) => pj.devicePath != null
                ? new JsonArray(new JsonObject { ["devicePath"] = pj.devicePath, ["name"] = pj.name, ["enabled"] = on }) : new JsonArray();
            var deskAudio = hw.audio.FirstOrDefault(a => a.isDefault && a.name?.Contains("BenQ") != true) ?? Audio("Haut-parleurs") ?? Audio("Speakers");
            scenes.Add(new JsonObject
            {
                ["id"] = Uid(), ["name"] = I18n.T("seed.projector"), ["shortcut"] = "Control+Alt+P", ["inputs"] = new JsonArray(),
                ["displays"] = PjDisplay(true), ["primary"] = new JsonObject { ["hwId"] = pj.hwId, ["device"] = pj.device }, ["audio"] = AudioRef(Audio("BenQ")),
            });
            scenes.Add(new JsonObject
            {
                ["id"] = Uid(), ["name"] = I18n.T("seed.desk"), ["shortcut"] = "Control+Alt+B", ["inputs"] = new JsonArray(),
                ["displays"] = PjDisplay(false), ["primary"] = new JsonObject { ["hwId"] = acers[0].hwId, ["device"] = acers[0].device }, ["audio"] = AudioRef(deskAudio),
            });
        }
        config["scenes"] = scenes;
    }

    // ---------------------------------------------------------------- scenes
    // Displays are stored by hardware ID (hwId) and/or devicePath (\\?\DISPLAY#BNQ4D03#…).
    // A disabled display has no \\.\DISPLAYn: it is found by devicePath after enabling it.
    Hardware SetHardware(Hardware hw)
    {
        hardware = hw;
        var paths = Obj("devicePaths");
        foreach (var m in hw.monitors) if (!string.IsNullOrEmpty(m.hwId) && m.devicePath != null) paths[m.hwId] = m.devicePath;
        return hw;
    }

    static string? Str(JsonNode? n, string key) => n?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    DisplayRef? ResolveRef(JsonNode? r)
    {
        if (r is not JsonObject) return null;
        string? hwId = Str(r, "hwId"), devicePath = Str(r, "devicePath"), device = Str(r, "device");
        var mons = hardware?.monitors ?? new List<Monitor>();
        var m = mons.FirstOrDefault(x => hwId != null && x.hwId == hwId)
            ?? mons.FirstOrDefault(x => devicePath != null && x.devicePath == devicePath)
            ?? (hwId == null && devicePath == null ? mons.FirstOrDefault(x => x.device == device) : null);
        return new DisplayRef(
            m?.device ?? device,
            devicePath ?? m?.devicePath ?? (hwId != null ? Str(config["devicePaths"], hwId) : null));
    }

    JsonObject? FindScene(string id) => Scenes.OfType<JsonObject>().FirstOrDefault(s => Str(s, "id") == id);

    async Task ApplyScene(string id)
    {
        var scene = FindScene(id) ?? throw new Exception(I18n.T("main.sceneNotFound"));
        if (applying) return;
        applying = true;
        try
        {
            if (hardware == null) SetHardware(await NativeService.List(false));
            // An input is skipped only if the monitor already reports it AND the last command the app
            // sent to this monitor was the same: right after a switch the Acer sometimes reports a stale
            // value, so reading alone is not enough.
            var lastInputs = Obj("lastInputs");
            var displayModes = Obj("displayModes");
            var targets = (scene["inputs"] as JsonArray ?? new()).OfType<JsonObject>()
                .Where(i => i["value"] is JsonValue v && v.TryGetValue<int>(out _)).ToList();
            var displays = (scene["displays"] as JsonArray ?? new()).OfType<JsonObject>()
                .Where(d => Str(d, "devicePath") != null && d["enabled"] is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False).ToList();
            var plan = new ScenePlan { Primary = ResolveRef(scene["primary"]), AudioId = Str(scene["audio"], "id") };
            foreach (var d in displays)
            {
                var path = Str(d, "devicePath")!;
                var on = d["enabled"]!.GetValue<bool>();
                // saved = exact path + modes stored when disabling (resolution, refresh rate, position)
                plan.Displays.Add((path, on, on ? Str(displayModes, path) : null));
            }
            foreach (var i in targets)
            {
                var hwId = Str(i, "hwId") ?? "";
                var value = i["value"]!.GetValue<int>();
                var model = hwId.Split('\\') is { Length: > 1 } p ? p[1] : "";
                var trust = lastInputs[hwId] is not JsonValue last || (last.TryGetValue<int>(out var lv) && lv == value);
                plan.Inputs.Add((ResolveRef(i)!, value, trust ? Profiles.ExpectedRead(model, value, config["inputProfiles"] as JsonObject) : null));
            }

            ApplyResult res;
            try { res = await NativeService.Apply(plan); }
            finally
            {
                if (plan.Primary != null || displays.Count > 0)
                    try { SetHardware(await NativeService.List(false)); } catch { /* keep the previous list */ }
            }
            if (res.errors.Count == 0)
                foreach (var i in targets) lastInputs[Str(i, "hwId") ?? ""] = i["value"]!.GetValue<int>();
            foreach (var (p, blob) in res.savedModes) if (!string.IsNullOrEmpty(blob)) displayModes[p] = blob;
            if (res.errors.Count > 0) { SaveConfig(); throw new Exception(string.Join("\n", res.errors)); }

            Log.Info("apply", $"{Str(scene, "name")} {JsonSerializer.Serialize(res, AppInfo.JsonCompact)}");
            config["lastSceneId"] = id;
            SaveConfig();   // also the signal the Stream Deck plugin waits for (lastSceneId)
            RefreshTray();
            Notify(I18n.T("main.applied", ("name", Str(scene, "name") ?? "")), "");
            window?.Send("state", PublicState());
            window?.Send("hardware", JsonSerializer.SerializeToNode(hardware, AppInfo.JsonCompact));
        }
        catch (Exception ex)
        {
            Notify(I18n.T("main.failed"), ex.Message, true);
            throw;
        }
        finally { applying = false; }
    }

    static string NormName(string? s)
    {
        var d = (s ?? "").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Trim().ToLowerInvariant();
    }

    void ApplySceneByName(string name)
    {
        var scene = FindScene(name) ?? Scenes.OfType<JsonObject>().FirstOrDefault(s => NormName(Str(s, "name")) == NormName(name));
        if (scene == null) { Notify(I18n.T("main.sceneNotFound"), I18n.T("main.noScene", ("name", name)), true); return; }
        _ = ApplyScene(Str(scene, "id")!).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>--scene "PC", --scene=PC or screenswitcher://scene/PC</summary>
    static string? SceneFromArgs(string[] argv)
    {
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a == "--scene" && i + 1 < argv.Length) return argv[i + 1];
            if (a.StartsWith("--scene=")) return a[8..];
            var prefix = AppInfo.Protocol + "://";
            if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = a[prefix.Length..].TrimEnd('/');
                if (rest.StartsWith("scene/", StringComparison.OrdinalIgnoreCase))
                {
                    var n = rest[6..];
                    try { return Uri.UnescapeDataString(n); } catch { return n; }
                }
            }
        }
        return null;
    }

    void Notify(string title, string body, bool force = false)
    {
        if (!force && Settings["notify"] is JsonValue v && v.GetValueKind() == JsonValueKind.False) return;
        // silent, like the Electron app's notifications; error icon for failures
        tray.Notify(title, body, force && title != AppInfo.Name);
    }

    // ---------------------------------------------------------------- shortcuts
    void RegisterShortcuts()
    {
        hotkeys.UnregisterAll();
        shortcutStatus.Clear();
        var seen = new HashSet<string>();
        foreach (var s in Scenes.OfType<JsonObject>())
        {
            var id = Str(s, "id"); var sc = Str(s, "shortcut");
            if (id == null || string.IsNullOrEmpty(sc)) continue;
            if (!seen.Add(sc)) { shortcutStatus[id] = "duplicate"; continue; }
            shortcutStatus[id] = hotkeys.Register(sc, () => _ = ApplyScene(id).ContinueWith(_ => { }, TaskScheduler.Default)) switch
            {
                Hotkeys.Result.Ok => "ok", Hotkeys.Result.Conflict => "conflict", _ => "invalid",
            };
        }
        Log.Info("shortcuts", string.Join(" | ", Scenes.OfType<JsonObject>().Where(s => Str(s, "shortcut") is { Length: > 0 })
            .Select(s => $"{Str(s, "name")}={Str(s, "shortcut")}:{shortcutStatus.GetValueOrDefault(Str(s, "id") ?? "")}")));
    }

    // ---------------------------------------------------------------- tray
    void RefreshTray()
    {
        var lastId = Str(config, "lastSceneId");
        var last = lastId != null ? FindScene(lastId) : null;
        var tip = AppInfo.Name + (last != null ? " — " + Str(last, "name") : "");
        tray.Text = tip;

        var old = tray.ContextMenuStrip;
        var menu = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
        var any = false;
        foreach (var s in Scenes.OfType<JsonObject>())
        {
            var id = Str(s, "id")!;
            var item = new ToolStripMenuItem(Str(s, "name")) { Checked = id == lastId };
            if (Str(s, "shortcut") is { Length: > 0 } sc) item.ShortcutKeyDisplayString = sc.Replace("Control", "Ctrl");
            item.Click += (_, _) => _ = ApplyScene(id).ContinueWith(_ => { }, TaskScheduler.Default);
            menu.Items.Add(item);
            any = true;
        }
        if (!any) menu.Items.Add(new ToolStripMenuItem(I18n.T("tray.none")) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(I18n.T("tray.edit"), null, (_, _) => ShowWindow());
        menu.Items.Add(I18n.T("tray.quit"), null, (_, _) => Application.Exit());
        tray.ContextMenuStrip = menu;
        old?.Dispose();
    }

    // ---------------------------------------------------------------- window
    void ShowWindow()
    {
        if (window == null || window.IsDisposed)
        {
            window = new MainForm(this);
            window.FormClosed += (_, _) => window = null;
        }
        window.Show();
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Activate();
    }

    JsonObject PublicState()
    {
        var status = new JsonObject();
        foreach (var (k, v) in shortcutStatus) status[k] = v;
        return new JsonObject
        {
            ["scenes"] = Scenes.DeepClone(), ["monitorNames"] = Obj("monitorNames").DeepClone(), ["settings"] = Settings.DeepClone(),
            ["devicePaths"] = Obj("devicePaths").DeepClone(), ["lastSceneId"] = config["lastSceneId"]?.DeepClone(),
            ["shortcutStatus"] = status, ["inputProfiles"] = Obj("inputProfiles").DeepClone(),
            ["lang"] = I18n.Lang, ["systemLang"] = I18n.SystemLang, ["autostart"] = SystemIntegration.IsAutostart(),
            ["accent"] = AccentColor(),
        };
    }

    /// <summary>Windows accent color ("#rrggbb"), or null. DWM stores it as 0xAABBGGRR.</summary>
    static string? AccentColor()
    {
        try
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int v)
                return $"#{v & 0xff:x2}{(v >> 8) & 0xff:x2}{(v >> 16) & 0xff:x2}";
        }
        catch (Exception ex) { Log.Info("accent", ex.Message); }
        return null;
    }

    void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color or Microsoft.Win32.UserPreferenceCategory.VisualStyle)
            window?.Send("state", PublicState());
    }

    // ---------------------------------------------------------------- UI calls (window.api)
    static int Int(JsonNode? n) => n!.GetValue<int>();

    public async Task<JsonNode?> Handle(string cmd, JsonArray args, MainForm form)
    {
        JsonNode? Arg(int i) => i < args.Count ? args[i] : null;
        switch (cmd)
        {
            case "state": return PublicState();
            case "hardware": return JsonSerializer.SerializeToNode(SetHardware(await NativeService.List(true)), AppInfo.JsonCompact);
            case "apply": await ApplyScene(Arg(0)!.GetValue<string>()); return null;
            case "save":
            {
                var patch = Arg(0) as JsonObject ?? new JsonObject();
                if (patch["scenes"] is JsonArray sc) config["scenes"] = sc.DeepClone();
                if (patch["monitorNames"] is JsonObject mn) config["monitorNames"] = mn.DeepClone();
                if (patch["settings"] is JsonObject st)
                {
                    foreach (var (k, v) in st) Settings[k] = v?.DeepClone();
                    if (st.ContainsKey("language")) ApplyLang();
                }
                if (Str(config, "lastSceneId") is string last && FindScene(last) == null) config["lastSceneId"] = null;
                SaveConfig();
                RegisterShortcuts();
                RefreshTray();
                return PublicState();
            }
            case "autostart": SystemIntegration.SetAutostart(Arg(0)?.GetValue<bool>() == true); return SystemIntegration.IsAutostart();
            // while capturing a shortcut, global shortcuts are disabled
            case "capture":
                if (Arg(0)?.GetValue<bool>() == true) hotkeys.UnregisterAll(); else RegisterShortcuts();
                return PublicState();
            case "scene-command":
            {
                var name = Arg(0)?.GetValue<string>() ?? "";
                return new JsonObject
                {
                    ["command"] = $"\"{AppInfo.ExePath}\" --scene \"{name}\"",
                    ["url"] = $"{AppInfo.Protocol}://scene/{Uri.EscapeDataString(name)}",
                };
            }
            case "copy":
            {
                // Clipboard.SetText rejects an empty string; a JSON string node gives its value, not its quoted form
                var text = Arg(0) is JsonValue v && v.TryGetValue<string>(out var str) ? str : Arg(0)?.ToJsonString() ?? "";
                if (text.Length > 0) Clipboard.SetText(text); else Clipboard.Clear();
                return true;
            }
            // "Test" button: the last sent value changes, so the next scene must not skip this monitor
            case "test-input":
            {
                var value = Int(Arg(1));
                await NativeService.SetInput(ResolveRef(Arg(0))!, value);
                Obj("lastInputs")[Str(Arg(0), "hwId") ?? ""] = value;
                SaveConfig();
                return true;
            }
            // input wizard: sends a code, waits for the monitor to switch and returns the input read back (-1 if no answer)
            case "ddc-probe":
            {
                var value = Int(Arg(1));
                var wait = Arg(2) is JsonValue w && w.TryGetValue<int>(out var ms) ? ms : 2500;
                var read = await NativeService.Probe(ResolveRef(Arg(0))!, value, wait);
                Obj("lastInputs")[Str(Arg(0), "hwId") ?? ""] = value;
                SaveConfig();
                return new JsonObject { ["read"] = read };
            }
            // profile found by the wizard for a model (null = back to standard / built-in codes)
            case "save-input-profile":
            {
                var model = Arg(0)!.GetValue<string>();
                var all = Obj("inputProfiles");
                if (Arg(1) is JsonObject prof) all[model] = prof.DeepClone(); else all.Remove(model);
                SaveConfig();
                return PublicState();
            }
            case "window-on-monitor": return form.Bounds.IntersectsWith(RectOf(Arg(0)));
            case "window-move-away": return form.MoveAwayFrom(RectOf(Arg(0)));
            case "window-theme": form.SetDark(Arg(0)?.GetValue<bool>() != false); return null;
            default: throw new Exception("Unknown command: " + cmd);
        }
    }

    // display rectangle sent by the UI, in physical pixels (like display positions)
    static Rectangle RectOf(JsonNode? n) => new(Int(n?["x"]), Int(n?["y"]), Int(n?["width"]), Int(n?["height"]));

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        hotkeys.Dispose();
        tray.Dispose();
    }
}
