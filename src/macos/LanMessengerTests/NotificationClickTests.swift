import XCTest
import UserNotifications
@testable import LanMessenger

// A clicked notification opens the conversation it was about. The click itself
// comes from macOS and needs a packaged app; this covers everything after it.
@MainActor
final class NotificationClickTests: XCTestCase {

    private let service = NotificationService.shared
    private var savedListener: ((String?) -> Void)?

    override func setUp() async throws {
        savedListener = service.onOpened
        service.onOpened = nil
    }

    override func tearDown() async throws { service.onOpened = savedListener }

    func testANotificationNamesItsConversation() {
        let content = NotificationService.content(title: "Sam", body: "hello", conversation: "key-of-sam")
        XCTAssertEqual(NotificationService.conversation(in: content), "key-of-sam")
    }

    /// Notifications posted by an older version are still in Notification
    /// Centre after an update, and say nothing about their conversation.
    func testANotificationFromAnOlderVersionNamesNone() {
        XCTAssertNil(NotificationService.conversation(in: UNMutableNotificationContent()))
    }

    func testAClickReachesTheListener() {
        var opened: [String?] = []
        service.onOpened = { opened.append($0) }
        service.noteClick(on: "A")
        service.noteClick(on: nil)
        XCTAssertEqual(opened, ["A", nil])
    }

    /// The click that starts the app arrives before there is anybody to tell.
    func testAClickBeforeTheModelExistsIsKeptAndDeliveredOnce() {
        service.noteClick(on: "A")
        let delivered = expectation(description: "delivered")
        var opened: [String?] = []
        service.onOpened = { opened.append($0); delivered.fulfill() }
        wait(for: [delivered], timeout: 2)

        service.onOpened = { opened.append($0) }
        let settled = expectation(description: "main queue drained")
        DispatchQueue.main.async { settled.fulfill() }
        wait(for: [settled], timeout: 2)
        XCTAssertEqual(opened, ["A"])
    }
}
