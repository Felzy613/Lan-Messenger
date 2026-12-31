import XCTest
import CoreGraphics
@testable import LanMessenger

/// What the injector would have posted. Nothing here posts anything: the events
/// go into an array, because the real tap would move the pointer of whoever is
/// running the tests.
@MainActor
final class RemoteInputInjectorTests: XCTestCase {

    private var posted: [CGEvent] = []
    private var grant = RemoteGrant.control
    private var surface = CGRect(x: 0, y: 0, width: 1512, height: 982)

    private func makeInjector() -> RemoteInputInjector {
        RemoteInputInjector(grant: { self.grant }, surface: { self.surface },
                            post: { self.posted.append($0) })
    }

    // MARK: - Where a click lands

    func testAClickLandsOnTheSharedDisplayInItsOwnPoints() {
        // A second display, to the right of the main one and set a little higher.
        surface = CGRect(x: 1512, y: -200, width: 1920, height: 1080)
        makeInjector().inject([.pointerMove(x: 0, y: 0), .pointerMove(x: 1, y: 1)])

        XCTAssertEqual(posted.map(\.location),
                       [CGPoint(x: 1512, y: -200), CGPoint(x: 3431, y: 879)])
    }

    func testAMovedDisplayIsFollowedWithoutANewSession() {
        let injector = makeInjector()
        injector.inject([.pointerMove(x: 0, y: 0)])
        surface.origin = CGPoint(x: -1512, y: 0)
        injector.inject([.pointerMove(x: 0, y: 0)])
        XCTAssertEqual(posted.map(\.location.x), [0, -1512])
    }

    func testNothingIsClickedWhenTheSharedDisplayIsGone() {
        let injector = makeInjector()
        injector.inject([.pointerButton(button: .left, down: true, x: 0.5, y: 0.5)])
        let down = posted.removeFirst()

        surface = .null
        injector.inject([.pointerMove(x: 0, y: 0),
                         .pointerButton(button: .right, down: true, x: 0, y: 0)])
        XCTAssertTrue(posted.isEmpty, "a position with no display to belong to was injected")

        // The button already down still has to come up.
        injector.inject([.pointerButton(button: .left, down: false, x: 0, y: 0)])
        XCTAssertEqual(posted.map(\.type), [.leftMouseUp])
        XCTAssertEqual(posted.first?.location, down.location)
    }

    // MARK: - Letting go

    func testEverythingHeldIsLiftedWhereThePointerIs() {
        let injector = makeInjector()
        injector.inject([.key(usage: 0xE3, down: true, repeating: false, modifiers: [.meta]),
                         .pointerButton(button: .left, down: true, x: 0.1, y: 0.1),
                         .pointerMove(x: 1, y: 1)])
        XCTAssertEqual(posted.last?.type, .leftMouseDragged)
        let last = posted.last?.location
        posted.removeAll()

        // Revoked first, as the session does it: letting go needs no grant.
        grant = .viewing
        injector.releaseEverything()

        XCTAssertEqual(posted.count, 2, "one key and one button")
        let command = HidKeyMap.virtualKey(for: 0xE3).map(Int64.init)
        XCTAssertEqual(posted.first?.getIntegerValueField(.keyboardEventKeycode), command)
        let up = posted.first { $0.type == .leftMouseUp }
        XCTAssertEqual(up?.location, last, "the drag was dropped somewhere else")

        posted.removeAll()
        injector.releaseEverything()
        XCTAssertTrue(posted.isEmpty)
    }

    func testWithoutAGrantNothingIsPosted() {
        grant = .viewing
        makeInjector().inject([.pointerMove(x: 0, y: 0), .text("x"),
                               .pointerScroll(dx: 0, dy: 5, x: 0, y: 0)])
        XCTAssertTrue(posted.isEmpty)
    }

    // MARK: - Scrolling

    private func lines(_ event: CGEvent, _ field: CGEventField) -> Int64 {
        event.getIntegerValueField(field)
    }

    func testScrollKeepsTheWiresSigns() {
        // Positive dy is up and positive dx is left, on the wire and in CGEvent.
        makeInjector().inject([.pointerScroll(dx: 2, dy: 3, x: 0.5, y: 0.5)])
        XCTAssertEqual(posted.count, 1)
        XCTAssertEqual(lines(posted[0], .scrollWheelEventDeltaAxis1), 3)
        XCTAssertEqual(lines(posted[0], .scrollWheelEventDeltaAxis2), 2)
    }

    func testSlowScrollingAddsUpInsteadOfVanishing() {
        let injector = makeInjector()
        for _ in 0..<8 { injector.inject([.pointerScroll(dx: 0, dy: -0.25, x: 0.5, y: 0.5)]) }
        XCTAssertEqual(posted.map { lines($0, .scrollWheelEventDeltaAxis1) }, [-1, -1])
    }
}
