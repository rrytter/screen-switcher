using System.Runtime.InteropServices;

namespace ScreenSwitcher;

/// <summary>
/// Global shortcuts (RegisterHotKey) on a message-only window. Accelerators use the format the UI
/// captures (Electron's): "Control+Alt+F1", "Super+Shift+P", "num5"…
/// </summary>
sealed class Hotkeys : NativeWindow, IDisposable
{
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    readonly Dictionary<int, Action> actions = new();
    int nextId = 1;

    public Hotkeys()
    {
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) });   // HWND_MESSAGE
    }

    public enum Result { Ok, Conflict, Invalid }

    public Result Register(string accelerator, Action action)
    {
        if (!TryParse(accelerator, out var mods, out var vk)) return Result.Invalid;
        var id = nextId++;
        if (!RegisterHotKey(Handle, id, mods | MOD_NOREPEAT, vk)) return Result.Conflict;
        actions[id] = action;
        return Result.Ok;
    }

    public void UnregisterAll()
    {
        foreach (var id in actions.Keys) UnregisterHotKey(Handle, id);
        actions.Clear();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && actions.TryGetValue((int)m.WParam, out var a)) { a(); return; }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        UnregisterAll();
        DestroyHandle();
    }

    static readonly Dictionary<string, uint> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Up"] = 0x26, ["Down"] = 0x28, ["Left"] = 0x25, ["Right"] = 0x27, ["Space"] = 0x20, ["Enter"] = 0x0D, ["Return"] = 0x0D,
        ["Tab"] = 0x09, ["Backspace"] = 0x08, ["Delete"] = 0x2E, ["Insert"] = 0x2D, ["Home"] = 0x24, ["End"] = 0x23,
        ["PageUp"] = 0x21, ["PageDown"] = 0x22, ["numadd"] = 0x6B, ["numsub"] = 0x6D, ["nummult"] = 0x6A, ["numdiv"] = 0x6F,
        ["numdec"] = 0x6E, ["MediaPlayPause"] = 0xB3, ["Scrolllock"] = 0x91, ["PrintScreen"] = 0x2C, ["Escape"] = 0x1B,
    };

    public static bool TryParse(string accelerator, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        var parts = accelerator.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        foreach (var p in parts[..^1])
        {
            switch (p.ToLowerInvariant())
            {
                case "control": case "ctrl": case "commandorcontrol": case "cmdorctrl": mods |= MOD_CONTROL; break;
                case "alt": case "option": mods |= MOD_ALT; break;
                case "shift": mods |= MOD_SHIFT; break;
                case "super": case "meta": case "win": mods |= MOD_WIN; break;
                default: return false;
            }
        }
        var k = parts[^1];
        if (k.Length == 1 && char.IsAsciiLetterOrDigit(k[0])) vk = char.ToUpperInvariant(k[0]);
        else if (k.Length is 2 or 3 && (k[0] == 'F' || k[0] == 'f') && int.TryParse(k[1..], out var f) && f is >= 1 and <= 24) vk = (uint)(0x70 + f - 1);
        else if (k.Length == 4 && k.StartsWith("num", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(k[3])) vk = (uint)(0x60 + (k[3] - '0'));
        else if (Named.TryGetValue(k, out var n)) vk = n;
        else return false;
        return true;
    }
}
