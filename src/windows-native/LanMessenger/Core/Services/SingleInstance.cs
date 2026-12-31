using System.Runtime.InteropServices;

namespace LanMessenger.Core.Services;

/// <summary>
/// Keeps LAN Messenger to one running copy per Windows session, and lets a
/// second launch bring the first one's window forward instead.
///
/// Two copies do not fail, which is what made this hard to see. The TCP
/// listener sets SO_REUSEADDR, and on Windows that lets both processes bind
/// port 54232 and hands each incoming connection to only one of them. So one
/// window receives the messages and the other sits there looking connected and
/// never shows them. Both also write the whole history and config files from
/// their own memory, so whichever saves last erases what the other received.
///
/// A second copy is easy to start by accident: the window hides to the tray, and
/// the obvious way back is the Start menu icon.
/// </summary>
/// <remarks>
/// A named mutex says whether a copy is running; a named event carries "show
/// yourself". Both are <c>Local\</c>, so two people signed in to one PC each get
/// their own. Windows drops the names when the process dies, however it dies, so
/// a crash cannot leave the app unable to start.
/// </remarks>
public sealed class SingleInstance : IDisposable
{
    /// <summary>The name the app itself runs under. Tests use their own.</summary>
    public const string AppName = "LanMessenger.DesktopApp";

    private const int AsfwAny = -1;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    private readonly Mutex           _mutex;
    private readonly EventWaitHandle _showRequested;
    private RegisteredWaitHandle?    _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle showRequested)
    {
        _mutex         = mutex;
        _showRequested = showRequested;
    }

    /// <summary>
    /// Claims <paramref name="name"/> for this process. Returns null when a copy
    /// already holds it, having asked that copy to show its window; the caller
    /// should then exit without starting anything.
    /// </summary>
    public static SingleInstance? TryAcquire(string name)
    {
        EventWaitHandle? show = null;
        try
        {
            // The event first. Whoever turns out to own the mutex then already
            // has the event open, so a launch that loses the race always has
            // something to signal.
            show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.show");
            var mutex = new Mutex(false, $@"Local\{name}.running", out var isFirst);
            if (isFirst) return new SingleInstance(mutex, show);

            mutex.Dispose();
            // Windows only lets the process the user just launched take the
            // foreground. That is this one, so pass the right on, or the first
            // copy's window flashes in the taskbar instead of coming forward.
            AllowSetForegroundWindow(AsfwAny);
            show.Set();
        }
        catch (UnauthorizedAccessException)
        {
            // The names exist but belong to a copy running as administrator. It
            // is still a running copy; it just cannot be signalled from here.
        }
        show?.Dispose();
        return null;
    }

    /// <summary>
    /// Calls <paramref name="show"/> on a pool thread each time another launch
    /// asks for the window. A request made before this is not lost: the event
    /// stays set until it is waited on.
    /// </summary>
    public void OnShowRequested(Action show) =>
        _wait ??= ThreadPool.RegisterWaitForSingleObject(
            _showRequested, (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    /// <summary>
    /// Gives the name up. Done as soon as a quitting copy has freed the port,
    /// not left to process exit, so a launch made while this copy is still
    /// closing opens a window instead of signalling one that is going away.
    /// </summary>
    public void Dispose()
    {
        _wait?.Unregister(null);
        _wait = null;
        _mutex.Dispose();
        _showRequested.Dispose();
    }
}
