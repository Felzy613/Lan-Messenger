using System.Runtime.InteropServices;

namespace LanMessenger.Core.Services;

/// <summary>
/// Things the user has to know about their data that did not stop the app from
/// starting. Collected while it starts and shown once the window is up.
/// </summary>
public static class StartupNotices
{
    private static readonly object _lock = new();
    private static readonly List<string> _texts = [];

    public static void Add(string text)
    {
        LanLogger.Warn("Startup", text);
        lock (_lock) _texts.Add(text);
    }

    public static List<string> Take()
    {
        lock (_lock)
        {
            var texts = _texts.ToList();
            _texts.Clear();
            return texts;
        }
    }

    /// <summary>Shows what was collected, without holding up the caller.</summary>
    public static void Present()
    {
        var texts = Take();
        if (texts.Count > 0) Show("Please check your LAN Messenger data", string.Join("\n\n", texts));
    }

    // A plain message box rather than a ContentDialog: only one of those can be
    // open at a time, and the import question may already be.
    public static void Show(string title, string text) =>
        Task.Run(() => MessageBox(0, text, title, MB_ICONWARNING | MB_SETFOREGROUND));

    /// <summary>Waits for an answer. True to try again, false to give up.</summary>
    public static bool AskToRetry(string title, string text) =>
        MessageBox(0, $"{text}\n\nChoose Retry to try again, or Cancel to close LAN Messenger.", title,
                   MB_RETRYCANCEL | MB_ICONERROR | MB_SETFOREGROUND) == IDRETRY;

    private const uint MB_RETRYCANCEL = 0x5, MB_ICONERROR = 0x10, MB_ICONWARNING = 0x30, MB_SETFOREGROUND = 0x10000;
    private const int IDRETRY = 4;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint hWnd, string text, string caption, uint type);
}
