namespace ScreenSwitcher;

/// <summary>Detected hardware, serialized as is for the UI (same shape as with the former PowerShell helper).</summary>
class Hardware
{
    public List<Monitor> monitors = new();
    public List<TargetInfo> targets = new();
    public List<AudioDevice> audio = new();
}

/// <summary>A detected monitor plus its readable name (MonitorInfo stays as the PowerShell helper knows it).</summary>
class Monitor : MonitorInfo
{
    public string? name;

    static readonly System.Reflection.FieldInfo[] Fields = typeof(MonitorInfo).GetFields();

    public static Monitor From(MonitorInfo m, string? name)
    {
        var r = new Monitor { name = name };
        foreach (var f in Fields) f.SetValue(r, f.GetValue(m));
        return r;
    }
}

/// <summary>What a scene asks for, displays already resolved (see App.ResolveRef).</summary>
class ScenePlan
{
    public DisplayRef? Primary;
    public string? AudioId;
    public List<(string devicePath, bool enabled, string? saved)> Displays = new();
    public List<(DisplayRef display, int value, int? skipIfRead)> Inputs = new();
}

record DisplayRef(string? Device, string? DevicePath);

class ApplyResult
{
    public List<string> sent = new(), skipped = new();
    public Dictionary<string, string> savedModes = new();
    public List<string> errors = new();
}

/// <summary>
/// Windows calls (Native.cs), run off the UI thread and one at a time: the DDC bus is slow
/// and the display steps of a scene must not interleave.
/// </summary>
static class NativeService
{
    static readonly SemaphoreSlim Gate = new(1, 1);

    static async Task<T> Run<T>(Func<T> fn)
    {
        await Gate.WaitAsync();
        try { return await Task.Run(fn); }
        finally { Gate.Release(); }
    }

    public static Task<Hardware> List(bool ddc) => Run(() =>
    {
        var targets = Display.ListTargets();
        // readable name from the EDID (CCD target name), indexed by model code (e.g. ACR080E)
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in targets)
        {
            var parts = (t.devicePath ?? "").Split('#');
            if (parts.Length > 1 && !string.IsNullOrEmpty(t.name)) names[parts[1]] = t.name;
        }
        var mons = Display.List(ddc).Select(m => Monitor.From(m, names.TryGetValue(m.model ?? "", out var n) ? n : m.model)).ToList();
        return new Hardware { monitors = mons, targets = targets, audio = Audio.List() };
    });

    /// <summary>Current \\.\DISPLAYn: by devicePath (stable, valid right after enabling), else the stored name.</summary>
    static string? Gdi(DisplayRef r) =>
        (r.DevicePath != null ? Display.GdiFromPath(r.DevicePath) : null) ?? r.Device;

    /// <summary>Order: enable displays → primary display → disable displays → audio → DDC inputs.</summary>
    public static Task<ApplyResult> Apply(ScenePlan s) => Run(() =>
    {
        var res = new ApplyResult();

        // 1. enable displays (before they can become primary or their audio output can be used)
        var enabled = false;
        foreach (var d in s.Displays.Where(d => d.enabled))
        {
            try
            {
                var r = Display.SetEnabled(d.devicePath, true, d.saved);
                if (r == null) res.skipped.Add("on:" + d.devicePath); else { enabled = true; res.sent.Add("on:" + d.devicePath); }
            }
            catch (Exception ex) { res.errors.Add("Enable display: " + ex.Message); }
        }
        if (enabled) Thread.Sleep(1500);

        // 2. primary display (SetPrimary does nothing if it already is)
        if (s.Primary != null)
        {
            try { Display.SetPrimary(Gdi(s.Primary)); }
            catch (Exception ex) { res.errors.Add("Primary display: " + ex.Message); }
        }

        // 3. disable displays (after the primary display has moved elsewhere)
        foreach (var d in s.Displays.Where(d => !d.enabled))
        {
            try
            {
                var r = Display.SetEnabled(d.devicePath, false, null);
                if (r == null) res.skipped.Add("off:" + d.devicePath); else { res.savedModes[d.devicePath] = r; res.sent.Add("off:" + d.devicePath); }
            }
            catch (Exception ex) { res.errors.Add("Disable display: " + ex.Message); }
        }

        // 4. audio output: the output of a just-enabled HDMI display takes a moment to appear
        if (s.AudioId != null)
        {
            try
            {
                AudioDevice? dev = null;
                for (var t = 0; t < 12; t++)
                {
                    dev = Audio.List().FirstOrDefault(a => a.id == s.AudioId);
                    if (dev != null || !enabled) break;
                    Thread.Sleep(500);
                }
                if (dev == null) throw new Exception("audio output missing (device unplugged or turned off?)");
                if (dev.isDefault) res.skipped.Add("audio"); else { Audio.SetDefault(s.AudioId); res.sent.Add("audio"); }
            }
            catch (Exception ex) { res.errors.Add("Audio: " + ex.Message); }
        }

        // 5. DDC input sources; skipIfRead = value the monitor reports when already on the right input
        foreach (var (display, value, skipIfRead) in s.Inputs)
        {
            try
            {
                var gdi = Gdi(display);
                if (skipIfRead != null && Display.GetInput(gdi) == skipIfRead) { res.skipped.Add(gdi ?? "?"); continue; }
                Display.SetInput(gdi, value);
                res.sent.Add(gdi ?? "?");
            }
            catch (Exception ex) { res.errors.Add($"Input {display.Device}: {ex.Message}"); }
        }
        return res;
    });

    /// <summary>Editor "Test" button: sends an input code right away.</summary>
    public static Task SetInput(DisplayRef r, int value) => Run(() => { Display.SetInput(Gdi(r), value); return true; });

    /// <summary>Input wizard: sends a code, lets the monitor switch, then reads the reported input (-1 = no answer).</summary>
    public static Task<int> Probe(DisplayRef r, int value, int waitMs) => Run(() =>
    {
        var gdi = Gdi(r);
        Display.SetInput(gdi, value);
        Thread.Sleep(waitMs);
        try { return Display.GetInput(gdi); } catch { return -1; }
    });
}
