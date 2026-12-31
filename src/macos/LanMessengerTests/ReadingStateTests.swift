import XCTest
@testable import LanMessenger

// Whether a message arriving now needs a notification. Mirrors ReadingStateTests.cs.
final class ReadingStateTests: XCTestCase {

    private func isReading(selected: String? = "A", appActive: Bool = true, windowOnScreen: Bool = true) -> Bool {
        ReadingState.isReading(conversation: "A", selected: selected,
                               appActive: appActive, windowOnScreen: windowOnScreen)
    }

    func testTheSelectedConversationInFrontIsBeingRead() {
        XCTAssertTrue(isReading())
    }

    /// The reported fault: the window was open, but behind another app, and a
    /// message to the selected conversation arrived without a notification.
    func testAWindowBehindAnotherAppIsNotBeingRead() {
        XCTAssertFalse(isReading(appActive: false))
    }

    func testAClosedMinimisedOrCoveredWindowIsNotBeingRead() {
        XCTAssertFalse(isReading(windowOnScreen: false))
    }

    func testAnotherConversationIsNotBeingRead() {
        XCTAssertFalse(isReading(selected: "B"))
        XCTAssertFalse(isReading(selected: nil))
    }
}
