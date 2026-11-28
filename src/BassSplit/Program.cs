using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using BassSplit.Audio;
using BassSplit.UI;

namespace BassSplit;

internal static class Program
{
    private static TrayApp? _tray; // keeps the app alive for the process lifetime

    /// <summary>
    /// BassSplit.exe [--tray]            start (hidden in tray with --tray)
    /// BassSplit.exe --cmd "mode off"    send a control command to the running instance and exit
    /// BassSplit.exe --engine ...        internal: the audio engine process, started by the app itself
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        // The engine process must not load WPF: keep this branch free of UI types.
        if (args.Length >= 4 && args[0] == "--engine")
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception, "[engine] ");
            return EngineServer.Run(args[1], int.Parse(args[2], CultureInfo.InvariantCulture),
                double.Parse(args[3], CultureInfo.InvariantCulture));
        }

        int cmdAt = Array.IndexOf(args, "--cmd");
        if (cmdAt >= 0)
        {
            AttachConsole(-1); // print to the calling console (this is a GUI exe)
            string cmd = string.Join(' ', args.Skip(cmdAt + 1));
            string? reply = ControlPipe.Send(cmd);
            Console.WriteLine(reply ?? "BassSplit is not running.");
            return reply == null ? 1 : 0;
        }

        using var mutex = new Mutex(true, @"Local\BassSplit.SingleInstance", out bool first);
        if (!first)
        {
            ControlPipe.Send("show");
            return 0;
        }
        return RunUi(args.Contains("--tray"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunUi(bool hidden)
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log(e.Exception); e.Handled = true; };
        Theme.Init(app);
        app.Startup += (_, _) =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            try { _tray = new TrayApp(startHidden: hidden); }
            catch (Exception ex)
            {
                // Without a tray there is no way to reach or quit this process, and it would hold the
                // single-instance mutex: log and exit instead of lingering invisibly.
                Log(ex, "[startup] ");
                app.Shutdown(1);
            }
        };
        app.Run();
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int pid);

    private static void Log(Exception? ex, string tag = "")
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.AppendAllText(Path.Combine(AppSettings.Folder, "error.log"), $"{DateTime.Now:O} {tag}{ex}\n");
        }
        catch { }
    }
}
