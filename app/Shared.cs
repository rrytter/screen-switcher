using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScreenSwitcher;

/// <summary>Paths, JSON options and embedded files.</summary>
static class AppInfo
{
    public const string AppId = "ScreenSwitcher.App";   // AppUserModelID (taskbar, Start menu shortcut)
    public const string Protocol = "screenswitcher";
    public const string Name = "Screen Switcher";

    public static string ExePath => Environment.ProcessPath!;

    /// <summary>%APPDATA%\screen-switcher (shared with the Stream Deck plugin); SS_USER_DATA for a test instance.</summary>
    public static string UserData =>
        Environment.GetEnvironmentVariable("SS_USER_DATA") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "screen-switcher");

    /// <summary>Local, machine-only files (log, WebView2 cache): not in %APPDATA%, which the plugin watches.</summary>
    public static string LocalData
    {
        get
        {
            var d = Environment.GetEnvironmentVariable("SS_USER_DATA") is { Length: > 0 } u
                ? Path.Combine(u, "local")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "screen-switcher");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        IndentSize = 2,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // keep accents readable in config.json
    };

    public static readonly JsonSerializerOptions JsonCompact = new()
    {
        IncludeFields = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Folder of the web files when run from the repository (live edits of renderer/), else null (embedded).</summary>
    public static readonly string? SourceRoot = FindSourceRoot();

    static string? FindSourceRoot()
    {
        if (Environment.GetEnvironmentVariable("SS_EMBEDDED") == "1") return null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "renderer", "index.html")) && File.Exists(Path.Combine(d.FullName, "src", "i18n.js")))
                return d.FullName;
        return null;
    }

    /// <summary>A web file (renderer/…, src/…, assets/…): from the repository in development, else embedded.</summary>
    public static Stream? OpenWebFile(string path)
    {
        path = path.TrimStart('/');
        if (path.Contains("..")) return null;
        if (SourceRoot != null)
        {
            var f = Path.Combine(SourceRoot, path.Replace('/', Path.DirectorySeparatorChar));
            // read into memory: WebView2 keeps a response stream open for a while, and an open
            // FileStream (FileShare.Read) blocks every edit of the file while the app runs
            return File.Exists(f) ? new MemoryStream(File.ReadAllBytes(f), writable: false) : null;
        }
        return Assembly.GetExecutingAssembly().GetManifestResourceStream(path);
    }

    public static string ReadWebText(string path)
    {
        using var s = OpenWebFile(path) ?? throw new FileNotFoundException(path);
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }
}

static class Log
{
    static readonly object Gate = new();
    static readonly string FilePath = Path.Combine(AppInfo.LocalData, "app.log");
    static bool started;

    public static void Info(string tag, string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{tag}] {msg}";
        System.Diagnostics.Debug.WriteLine(line);
        lock (Gate)
        {
            try
            {
                if (!started) { File.WriteAllText(FilePath, ""); started = true; }   // one log per run
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch { /* the log is best effort */ }
        }
    }
}

/// <summary>
/// Texts of src/i18n.js (the single source, shared with the UI and the Stream Deck plugin).
/// The file is read, not executed: entries are 'key': 'text' pairs inside the en: { } and fr: { } blocks.
/// </summary>
static class I18n
{
    static readonly Dictionary<string, Dictionary<string, string>> Strings = Load();
    public static string Lang { get; private set; } = "en";

    static Dictionary<string, Dictionary<string, string>> Load()
    {
        var all = new Dictionary<string, Dictionary<string, string>>();
        try
        {
            var src = AppInfo.ReadWebText("src/i18n.js");
            src = Regex.Replace(src, @"^\s*//.*$", "", RegexOptions.Multiline);
            var start = src.IndexOf("const STRINGS", StringComparison.Ordinal);
            var blocks = Regex.Matches(src[start..], @"^    (\w+): \{(.*?)^    \},", RegexOptions.Multiline | RegexOptions.Singleline);
            var entry = new Regex(@"'([\w.\-]+)'\s*:\s*('(?:[^'\\]|\\.)*'|""(?:[^""\\]|\\.)*"")");
            foreach (Match b in blocks)
            {
                var d = new Dictionary<string, string>();
                foreach (Match e in entry.Matches(b.Groups[2].Value)) d[e.Groups[1].Value] = Unquote(e.Groups[2].Value);
                all[b.Groups[1].Value] = d;
            }
            Log.Info("i18n", string.Join(", ", all.Select(kv => $"{kv.Key}={kv.Value.Count}")));
        }
        catch (Exception ex) { Log.Info("i18n", "load failed: " + ex.Message); }
        return all;
    }

    static string Unquote(string q) =>
        Regex.Replace(q[1..^1], @"\\(u[0-9a-fA-F]{4}|.)", m =>
        {
            var c = m.Groups[1].Value;
            return c[0] switch
            {
                'n' => "\n", 't' => "\t",
                'u' when c.Length == 5 => ((char)Convert.ToInt32(c[1..], 16)).ToString(),
                _ => c,
            };
        });

    /// <summary>Language from a locale code ("fr-FR"…); English by default.</summary>
    public static string Detect(string? locale) => Regex.IsMatch(locale ?? "", @"^fr\b", RegexOptions.IgnoreCase) ? "fr" : "en";

    /// <summary>
    /// Windows UI language, or the one forced by a --lang=xx-XX argument (test instances, like Chromium's
    /// --lang flag with the Electron app).
    /// </summary>
    public static string SystemLang => Detect(ForcedLocale ?? CultureInfo.CurrentUICulture.Name);

    static readonly string? ForcedLocale = Environment.GetCommandLineArgs()
        .Where(a => a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase)).Select(a => a[7..]).LastOrDefault();

    public static void SetLang(string? l) => Lang = l != null && Strings.ContainsKey(l) ? l : "en";

    public static string T(string key, params (string name, string value)[] p)
    {
        string? s = null;
        if (Strings.TryGetValue(Lang, out var d)) d.TryGetValue(key, out s);
        if (s == null && Strings.TryGetValue("en", out var en)) en.TryGetValue(key, out s);
        if (s == null) return key;
        foreach (var (n, v) in p) s = s.Replace("{" + n + "}", v);
        return s;
    }
}

/// <summary>
/// Input codes of non-standard monitors: built-in profiles of src/profiles.js (MODEL_PROFILES, read not executed)
/// and the profiles found by the wizard (config.inputProfiles), which win.
/// </summary>
static class Profiles
{
    // model → (written code → value read back)
    static readonly Dictionary<string, Dictionary<int, int>> BuiltIn = Load();

    static Dictionary<string, Dictionary<int, int>> Load()
    {
        var r = new Dictionary<string, Dictionary<int, int>>();
        try
        {
            var src = Regex.Replace(AppInfo.ReadWebText("src/profiles.js"), @"//.*$", "", RegexOptions.Multiline);
            foreach (Match m in Regex.Matches(src, @"^\s{4}(\w+):\s*\{(.*?)^\s{4}\},", RegexOptions.Multiline | RegexOptions.Singleline))
            {
                var rb = Regex.Match(m.Groups[2].Value, @"readBack:\s*\{([^}]*)\}");
                if (!rb.Success) continue;
                var map = new Dictionary<int, int>();
                foreach (Match p in Regex.Matches(rb.Groups[1].Value, @"(0x[0-9a-fA-F]+|\d+)\s*:\s*(0x[0-9a-fA-F]+|\d+)"))
                    map[Num(p.Groups[1].Value)] = Num(p.Groups[2].Value);
                r[m.Groups[1].Value] = map;
            }
        }
        catch (Exception ex) { Log.Info("profiles", "load failed: " + ex.Message); }
        return r;
    }

    static int Num(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt32(s[2..], 16) : int.Parse(s);

    /// <summary>Value the monitor reports once on the requested input (standard: the written code).</summary>
    public static int ExpectedRead(string model, int value, JsonObject? learned)
    {
        if (learned?[model] is JsonObject p)
        {
            if (p["readBack"] is JsonObject rb && rb[value.ToString()] is JsonValue v && v.TryGetValue<int>(out var n)) return n;
            return value;
        }
        return BuiltIn.TryGetValue(model, out var map) && map.TryGetValue(value, out var r) ? r : value;
    }
}
