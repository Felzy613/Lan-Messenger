import Foundation
import UserNotifications

// Wraps UNUserNotificationCenter for inbound message and file notifications.
// Request authorization on first launch.
final class NotificationService: NSObject, UNUserNotificationCenterDelegate {

    static let shared = NotificationService()
    private override init() {}

    /// False when the process has no app bundle around it — which is exactly
    /// what `swift run` produces.
    ///
    /// `UNUserNotificationCenter.current()` does not fail gracefully there. It
    /// raises `NSInternalInconsistencyException` with "bundleProxyForCurrentProcess
    /// is nil", from inside a `dispatch_once`, during
    /// `applicationWillFinishLaunching` — so the app dies before its first
    /// window and the backtrace points at SwiftUI rather than at the cause.
    ///
    /// Guarding here rather than at the call sites keeps `swift run` usable as a
    /// development loop, which matters: the alternative is packaging a signed
    /// bundle to check any UI change.
    private var isBundled: Bool { Bundle.main.bundleIdentifier != nil }

    /// Told which conversation a clicked notification was about, or nil when
    /// the notification did not say. Called on the main queue.
    ///
    /// A click can be what started the app, and then it is delivered before
    /// there is a model to open anything. It is kept until this is set.
    var onOpened: ((String?) -> Void)? {
        didSet {
            guard let onOpened, let click = undeliveredClicks.last else { return }
            undeliveredClicks = []
            // Not from inside whatever is setting this: that is the model's own
            // initialiser, and opening a conversation publishes changes.
            DispatchQueue.main.async { onOpened(click) }
        }
    }
    private var undeliveredClicks: [String?] = []

    /// Must run before the app finishes launching: macOS hands over the click
    /// that started the app at that moment, and drops it if nobody is listening.
    func startListening() {
        guard isBundled else { return }
        UNUserNotificationCenter.current().delegate = self
    }

    func requestAuthorization() {
        guard isBundled else {
            NetLogger.info("Notify", "unbundled process — notifications disabled")
            return
        }
        let center = UNUserNotificationCenter.current()
        // Must set delegate before requesting auth so willPresent fires correctly.
        center.delegate = self
        center.requestAuthorization(options: [.alert, .sound, .badge]) { _, _ in }
    }

    // Without this, macOS suppresses banners whenever the app is "active" —
    // which includes window-closed and minimized states, not just foreground.
    func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        willPresent notification: UNNotification,
        withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void
    ) {
        completionHandler([.banner, .sound])
    }

    func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        didReceive response: UNNotificationResponse,
        withCompletionHandler completionHandler: @escaping () -> Void
    ) {
        // Swiping a notification away also lands here, and must not open a window.
        let clicked = response.actionIdentifier == UNNotificationDefaultActionIdentifier
        let conversation = Self.conversation(in: response.notification.request.content)
        DispatchQueue.main.async {
            if clicked { self.noteClick(on: conversation) }
            completionHandler()
        }
    }

    func noteClick(on conversation: String?) {
        if let onOpened {
            onOpened(conversation)
        } else {
            undeliveredClicks.append(conversation)
        }
    }

    // MARK: - Content

    /// The conversation id (`PeerID`) travels in the notification itself, so a
    /// click still knows its thread after a restart.
    private static let conversationKey = "conversation"

    static func content(title: String, body: String, conversation: String) -> UNMutableNotificationContent {
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.sound = .default
        content.userInfo = [conversationKey: conversation]
        return content
    }

    static func conversation(in content: UNNotificationContent) -> String? {
        content.userInfo[conversationKey] as? String
    }

    func showMessage(in conversation: String, from sender: String, text: String) {
        deliver(content: Self.content(title: sender, body: String(text.prefix(80)), conversation: conversation),
                id: "msg-\(UUID().uuidString)")
    }

    func showFileReceived(in conversation: String, from sender: String, filename: String) {
        deliver(content: Self.content(title: "File from \(sender)", body: filename, conversation: conversation),
                id: "file-\(UUID().uuidString)")
    }

    private func deliver(content: UNMutableNotificationContent, id: String) {
        let request = UNNotificationRequest(
            identifier: id,
            content: content,
            trigger: nil   // deliver immediately
        )
        guard isBundled else { return }
        UNUserNotificationCenter.current().add(request, withCompletionHandler: nil)
    }
}
