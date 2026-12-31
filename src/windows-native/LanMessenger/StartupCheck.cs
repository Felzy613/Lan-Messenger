using LanMessenger.Core.Crypto;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Services;

namespace LanMessenger;

/// <summary>
/// Makes sure the identity key, the config and the history are really loaded
/// before anything else runs.
///
/// Going on without one of them is what used to destroy it: a stand-in key
/// announces a stranger to every contact, and an empty config or history is
/// written over the real one by the first save. So the app does not start. It
/// says what is wrong and offers another try, and it changes nothing. Mirrors
/// <c>StartupCheck.swift</c>.
/// </summary>
public static class StartupCheck
{
    public sealed record Problem(string Title, string Text, Action Retry);

    /// <summary>
    /// The first thing that is not loaded. The order matters: the history needs
    /// the key to decrypt and the contacts to be filed, so it is not even
    /// opened until both are there.
    /// </summary>
    public static Problem? FirstProblem(KeyManager keys, string keyPath,
                                        Func<ConfigStore> openConfig, Func<HistoryStore> openHistory)
    {
        if (keys.Failure is { } keyReason)
            return new("LAN Messenger can't read its identity key",
                $"{keyReason}\n\n{keyPath}\n\n" +
                "Without it your contacts would see a stranger and your message history could not be opened, " +
                "so nothing was changed.\n\n" +
                "To give up this identity and start with a new one, first move this file to another folder.",
                keys.Load);

        var config = openConfig();
        if (config.LoadFailure is { } configReason)
            return new("LAN Messenger can't open its settings",
                Unreadable(config.ConfigFilePath, "your contacts and unsent messages", configReason), config.Load);

        var history = openHistory();
        if (history.LoadFailure is { } historyReason)
            return new("LAN Messenger can't open your message history",
                Unreadable(config.HistoryFilePath, "your messages", historyReason), history.Load);

        return null;
    }

    private static string Unreadable(string path, string contents, string reason) =>
        $"The file is there but could not be read: {reason}\n\n{path}\n\n" +
        $"It holds {contents}, so LAN Messenger will not start without it. Nothing was changed.\n\n" +
        $"To start without it, first move this file and \"{Path.GetFileName(path)}.bak\" to another folder.";

    /// <summary>
    /// Called before the main window exists, so nothing has opened a port or
    /// saved a file yet. False when the user gave up and the app has to exit.
    /// </summary>
    public static bool Run()
    {
        while (FirstProblem(KeyManager.Shared, DpapiKeyStorage.DefaultPath,
                            () => ConfigStore.Shared, () => HistoryStore.Shared) is { } problem)
        {
            if (!StartupNotices.AskToRetry(problem.Title, problem.Text)) return false;
            problem.Retry();
        }
        if (KeyManager.Shared.CreatedKey && !ConfigStore.Shared.IsFirstRun)
            StartupNotices.Add("LAN Messenger's identity key file was gone, so a new one was made. " +
                "Your contacts will see you as a new person until they add you again.");
        return true;
    }
}
