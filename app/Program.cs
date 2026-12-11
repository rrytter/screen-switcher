using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace ScreenSwitcher;

static class Program
{
    // per user session: a second launch (shortcut, protocol link, --scene) hands its arguments to the first one
    static readonly string InstanceName = "ScreenSwitcher." + Environment.UserName
        + (Environment.GetEnvironmentVariable("SS_USER_DATA") is { Length: > 0 } d
            // stable across processes (string.GetHashCode is randomized per process)
            ? "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(d.ToLowerInvariant())))[..12]
            : "");

    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\" + InstanceName, out var first);
        if (!first) { Forward(args); return; }

        ApplicationConfiguration.Initialize();
        SystemIntegration.SetAppId();
        Log.Info("start", $"{AppInfo.ExePath} {string.Join(' ', args)} (web files: {AppInfo.SourceRoot ?? "embedded"})");

        // UI thread context, captured before Application.Run, for the pipe listener
        var ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ui);
        using var app = new App();
        Listen(args2 => ui.Post(_ => app.OnSecondInstance(args2), null));
        app.Start(args);
        Application.Run();
    }

    static void Forward(string[] args)
    {
        try
        {
            SystemIntegration.AllowForeground();   // the running instance may then bring its window to the front
            using var pipe = new NamedPipeClientStream(".", InstanceName, PipeDirection.Out);
            pipe.Connect(3000);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(args));
            pipe.Write(bytes);
        }
        catch { /* first instance busy or closing: nothing else to do */ }
    }

    static void Listen(Action<string[]> onArgs)
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(InstanceName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    pipe.WaitForConnection();
                    using var ms = new MemoryStream();
                    pipe.CopyTo(ms);
                    var args = JsonSerializer.Deserialize<string[]>(ms.ToArray()) ?? [];
                    onArgs(args);
                }
                catch (Exception ex) { Log.Info("instance", ex.Message); Thread.Sleep(200); }
            }
        }) { IsBackground = true, Name = "second-instance" };
        t.Start();
    }
}
