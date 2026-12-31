import AppKit

/// Makes sure the identity key, the config and the history are really loaded
/// before anything else runs.
///
/// Going on without one of them is what used to destroy it: a stand-in key
/// announces a stranger to every contact, and an empty config or history is
/// written over the real one by the first save. So the app does not start. It
/// says what is wrong and offers another try, and it changes nothing. Mirrors
/// `StartupCheck.cs`.
enum StartupCheck {

    struct Problem {
        let title: String
        let text: String
        let retry: () -> Void
    }

    /// The first thing that is not loaded. The order matters: the history needs
    /// the key to decrypt and the contacts to be filed, so it is not even
    /// opened until both are there.
    static func firstProblem(keys: KeyManager,
                             config: @autoclosure () -> ConfigStore,
                             history: @autoclosure () -> HistoryStore) -> Problem? {
        if let reason = keys.failure {
            return Problem(
                title: "LAN Messenger can’t read its identity key",
                text: "The key is stored in your Keychain. \(reason)\n\n"
                    + "Without it your contacts would see a stranger and your message history could not be opened, "
                    + "so nothing was changed. Unlock the Keychain, allow access if you are asked, and try again.\n\n"
                    + "To give up this identity and start with a new one, first delete the item "
                    + "“com.dave.lanmessenger” in Keychain Access.",
                retry: keys.load)
        }
        let config = config()
        if let reason = config.loadFailure {
            return Problem(
                title: "LAN Messenger can’t open its settings",
                text: unreadable(config.configFileURL, holding: "your contacts and unsent messages", reason),
                retry: config.load)
        }
        let history = history()
        if let reason = history.loadFailure {
            return Problem(
                title: "LAN Messenger can’t open your message history",
                text: unreadable(config.historyFileURL, holding: "your messages", reason),
                retry: history.load)
        }
        return nil
    }

    private static func unreadable(_ file: URL, holding contents: String, _ reason: String) -> String {
        "The file is there but could not be read: \(reason)\n\n\(file.path)\n\n"
            + "It holds \(contents), so LAN Messenger will not start without it. Nothing was changed.\n\n"
            + "To start without it, first move this file and “\(file.lastPathComponent).bak” to another folder."
    }

    /// Called before AppKit is up and before `AppModel` exists, so nothing has
    /// opened a port or saved a file yet.
    static func run() {
        guard !TestIsolation.isActive else { return }
        while let problem = firstProblem(keys: .shared, config: .shared, history: .shared) {
            // Not NSAlert: that would create NSApplication before SwiftUI does.
            var response: CFOptionFlags = 0
            let status = CFUserNotificationDisplayAlert(
                0, kCFUserNotificationStopAlertLevel, nil, nil, nil,
                problem.title as CFString, problem.text as CFString,
                "Try Again" as CFString, "Quit" as CFString, nil, &response)
            guard status == 0, response & 0x3 == kCFUserNotificationDefaultResponse else { exit(0) }
            problem.retry()
        }
        if KeyManager.shared.createdKey, !ConfigStore.shared.isFirstRun {
            StartupNotices.add("There was no identity key for LAN Messenger in your Keychain, so a new one was made. "
                + "Your contacts will see you as a new person until they add you again.")
        }
    }
}

/// Things the user has to know about their data that did not stop the app from
/// starting. Collected while it starts and shown once the window is up.
enum StartupNotices {
    private static let lock = NSLock()
    private static var texts: [String] = []

    static func add(_ text: String) {
        NetLogger.warn("Startup", text)
        lock.withLock { texts.append(text) }
    }

    static func take() -> [String] {
        lock.withLock {
            defer { texts = [] }
            return texts
        }
    }

    @MainActor
    static func present() {
        let texts = take()
        guard !texts.isEmpty else { return }
        let alert = NSAlert()
        alert.messageText = "Please check your LAN Messenger data"
        alert.informativeText = texts.joined(separator: "\n\n")
        alert.alertStyle = .warning
        alert.runModal()
    }
}
