using LanMessenger.UI;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using System.Text;

namespace LanMessenger;

public partial class App : Application
{
    public MainWindow? MainWindow { get; private set; }

    private static readonly StringBuilder _diag = new();

    // Held for the life of the process; see SingleInstance.
    private static LanMessenger.Core.Services.SingleInstance? _instance;

    /// <summary>Called once a quitting copy has let go of the port, so a relaunch is not turned away.</summary>
    public static void ReleaseInstance()
    {
        // The next copy reads the history as soon as it has the name.
        FlushHistory();
        _instance?.Dispose();
        _instance = null;
    }

    private static bool _dataLoaded;

    // History is written in the background, so whatever ends the process has to
    // wait for the last save.
    private static void FlushHistory()
    {
        if (!_dataLoaded) return;
        try { LanMessenger.Core.Persistence.HistoryStore.Shared.Flush(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) { LogException("FlushHistory", ex); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint hWnd, string text, string caption, uint type);

    public App()
    {
        InitializeComponent();

        DebugSettings.IsBindingTracingEnabled = true;
        DebugSettings.IsXamlResourceReferenceTracingEnabled = true;
        DebugSettings.XamlResourceReferenceFailed += (_, e) =>
        {
            lock (_diag) _diag.AppendLine($"  XamlResourceReferenceFailed: {e.Message}");
        };
        DebugSettings.BindingFailed += (_, e) =>
        {
            lock (_diag) _diag.AppendLine($"  BindingFailed: {e.Message}");
        };

        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            LogAndAlert(e.Exception, startup: MainWindow is null);
        };

        // Application.UnhandledException only covers the XAML/UI thread. Faulted
        // fire-and-forget tasks and thread-pool callbacks otherwise die silently
        // (or, for unobserved task exceptions, at an unpredictable GC-triggered
        // moment). Log them so "the app just quit" reports leave a trail.
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            LogException("UnobservedTaskException", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogException("AppDomainUnhandled", ex);
        };
    }

    private static void LogException(string source, Exception ex)
    {
        try
        {
            LanMessenger.Core.Services.LanLogger.Crash(
                event_: source,
                name:   ex.GetType().Name,
                reason: ex.Message,
                stack:  ex.ToString());
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Before anything opens a port or reads history. Two copies would split
        // the incoming messages between two windows.
        _instance = LanMessenger.Core.Services.SingleInstance.TryAcquire(
            LanMessenger.Core.Services.SingleInstance.AppName);
        if (_instance is null)
        {
            LanMessenger.Core.Services.LanLogger.Info(
                "App", "already running: asked that copy to show its window, exiting");
            Environment.Exit(0);
            return;
        }

        try
        {
            // Also before anything opens a port: without the real key, config
            // and history this copy would overwrite them.
            if (!StartupCheck.Run())
            {
                ReleaseInstance();
                Environment.Exit(0);
                return;
            }
            _dataLoaded = true;
            // Signing out, and Environment.Exit, which the updater uses, go
            // through neither of the window's ways to quit.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushHistory();
            Microsoft.Win32.SystemEvents.SessionEnding += (_, _) => FlushHistory();

            var window = new MainWindow();
            MainWindow = window;
            window.Activate();
            LanMessenger.Core.Services.StartupNotices.Present();
            _instance.OnShowRequested(() =>
                window.DispatcherQueue.TryEnqueue(window.ShowWindowFromTray));
        }
        catch (Exception ex)
        {
            ReleaseInstance();
            LogAndAlert(ex);
            // Without a window this process is invisible, and it may already hold
            // the message port, so the next launch would receive nothing.
            Environment.Exit(1);
        }
    }

    private static void LogAndAlert(Exception ex, bool startup = true)
    {
        var logPath = "";
        try
        {
            // Route through LanLogger so the crash lands in the Logs directory
            // that rotation and "Export Logs" actually cover. It previously went
            // to a stray %APPDATA%\LanMessenger\crash.log that no support
            // bundle ever included — the one file you most want was the one file
            // the user could not send.
            logPath = LanMessenger.Core.Services.LanLogger.LogPathFor(
                LanMessenger.Core.Services.LanLogger.LogChannel.Crash);

            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.UtcNow:u}] HResult: 0x{ex.HResult:X8}");
            sb.AppendLine(ex.ToString());
            var chain = ex.InnerException;
            int depth = 0;
            while (chain != null && depth++ < 5)
            {
                sb.AppendLine($"  -- Inner ({depth}): {chain.GetType().Name}: {chain.Message}");
                chain = chain.InnerException;
            }
            foreach (System.Collections.DictionaryEntry kv in ex.Data)
                sb.AppendLine($"  -- Data[{kv.Key}]: {kv.Value}");
            lock (_diag)
            {
                if (_diag.Length > 0)
                {
                    sb.AppendLine("  -- Trace:");
                    sb.Append(_diag);
                }
            }
            LanMessenger.Core.Services.LanLogger.Crash(
                event_: startup ? "startup_failure" : "unhandled_exception",
                name:   ex.GetType().Name,
                reason: ex.Message,
                stack:  sb.ToString());
        }
        catch { }

        var inner = ex.InnerException != null ? $"\nCause: {ex.InnerException.Message}" : "";
        var hr    = $"\nHResult: 0x{ex.HResult:X8}";
        var detail = logPath.Length > 0 ? $"\n\nLog: {logPath}" : "";
        var lead    = startup ? "LAN Messenger failed to start:" : "LAN Messenger hit an unexpected error:";
        var caption = startup ? "LAN Messenger – Startup Error" : "LAN Messenger – Error";
        MessageBox(0,
            $"{lead}\n\n{ex.Message}{inner}{hr}{detail}",
            caption,
            0x10 /* MB_ICONERROR */);
    }
}
