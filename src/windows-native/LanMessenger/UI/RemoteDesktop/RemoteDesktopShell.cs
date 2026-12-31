using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Services;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;

namespace LanMessenger.UI.RemoteDesktop;

// The controller's view of WinUI: four windows-and-guards it can ask for, and a
// way onto the thread that owns them.
//
// Behind interfaces because what the controller decides — which session a click
// belongs to, what is torn down when, how many prompts may be up — is where the
// bugs were, and none of it could be reached by a test while it was `new`ing
// real windows.

/// <summary>The window a viewer watches in.</summary>
public interface IRemoteViewer : IVideoPresenter
{
    Action? OnClosed { get; set; }
    Action<IReadOnlyList<RemoteInputRecord>>? OnInput { get; set; }
    Action? OnRequestControl { get; set; }
    bool IsCapturing { get; set; }
    void SetPeerClockOffset(long offsetUs);
    void ShowHostState(RemoteHostState state);
    void Activate();
    void Close();
}

/// <summary>The strip a host sees for as long as their screen is shared.</summary>
public interface IRemoteHostIndicator
{
    Action? OnStopSharing { get; set; }
    Action? OnStopControl { get; set; }
    void ApplyGrant(string peerName, RemoteGrant grant);
    void Activate();
    void Hide();
}

/// <summary>A consent prompt that is on screen.</summary>
public interface IRemotePrompt
{
    void Activate();
    /// <summary>Closes it with this answer. Later answers are ignored.</summary>
    void Finish(RemoteConsentOutcome outcome);
}

public interface IRemoteDesktopShell
{
    /// <summary>
    /// Runs work on the thread that owns the windows: at once when already on it,
    /// queued otherwise. False when there is no such thread any more.
    /// </summary>
    /// <remarks>
    /// A WinUI window created on one thread and closed from another does not fail
    /// cleanly — it corrupts the XAML island's state and takes the process with
    /// it, usually somewhere unrelated.
    /// </remarks>
    bool Run(Action work);
    IRemoteViewer MakeViewer(string peerName);
    IRemoteHostIndicator MakeIndicator(string peerName, DateTime startedAt);
    IRemotePrompt MakePrompt(RemoteConsentRequest request, Action<RemoteConsentOutcome> onOutcome);
    IRemoteGuard MakeGuard();
    RemoteDesktopSession MakeSession(Action<RemoteAuditRecord> appendAudit);
}

/// <summary>The real one.</summary>
public sealed class WinUIRemoteDesktopShell : IRemoteDesktopShell
{
    public static WinUIRemoteDesktopShell Shared { get; } = new();

    /// <summary>The app's UI thread. Set by AppModel before anything can arrive.</summary>
    public DispatcherQueue? Dispatcher { get; set; }

    private WinUIRemoteDesktopShell() { }

    public bool Run(Action work)
    {
        var ui = Dispatcher;
        if (ui is null) return false;
        if (ui.HasThreadAccess)
        {
            work();
            return true;
        }
        return ui.TryEnqueue(() =>
        {
            // Nothing that runs inside a dispatcher callback may throw.
            try { work(); }
            catch (Exception ex) { LanLogger.Remote("error", reason: $"window work: {ex.Message}"); }
        });
    }

    public IRemoteViewer MakeViewer(string peerName) => new RemoteViewerWindow(peerName);

    public IRemoteHostIndicator MakeIndicator(string peerName, DateTime startedAt) =>
        new RemoteHostIndicatorWindow(peerName, RemoteGrant.Viewing, startedAt);

    public IRemotePrompt MakePrompt(RemoteConsentRequest request,
                                    Action<RemoteConsentOutcome> onOutcome) =>
        new RemoteConsentWindow(request.SessionId, request.Kind, request.PeerName, request.PeerIP,
                                request.PeerPublicKeyB64, request.Trust, onOutcome);

    public IRemoteGuard MakeGuard() => new RemoteSessionGuard();

    public RemoteDesktopSession MakeSession(Action<RemoteAuditRecord> appendAudit) => new(appendAudit);
}
