import XCTest
@testable import LanMessenger

// Every press the viewer sends has to be let go again, however the release goes
// missing. A host left holding Command behaves as if possessed.
final class RemoteHeldInputTests: XCTestCase {

    private let inside = RemoteHeldInput.Point(x: 0.25, y: 0.75)
    private let edge = RemoteHeldInput.Point(x: 1, y: 0.75)

    private func up(_ usage: UInt16) -> RemoteInputRecord {
        .key(usage: usage, down: false, repeating: false, modifiers: [])
    }

    // MARK: - Buttons

    func testAReleaseOutsideThePictureIsStillSent() {
        var held = RemoteHeldInput()
        XCTAssertEqual(held.press(.left, inside: inside),
                       [.pointerButton(button: .left, down: true, x: 0.25, y: 0.75)])

        XCTAssertEqual(held.move(inside: nil), [], "a bar is not part of the remote screen")
        XCTAssertEqual(held.release(.left, nearest: edge),
                       [.pointerButton(button: .left, down: false, x: 1, y: 0.75)],
                       "the drag ended in a letterbox bar and the host never heard")
        XCTAssertTrue(held.buttons.isEmpty)
    }

    func testAPressInTheBarsIsIgnoredAndSoIsItsRelease() {
        var held = RemoteHeldInput()
        XCTAssertEqual(held.press(.left, inside: nil), [])
        // Dragged onto the picture before letting go. The host never saw a
        // press, so a release would be a click it cannot explain.
        XCTAssertEqual(held.release(.left, nearest: inside), [])
    }

    func testButtonsAreTrackedSeparately() {
        var held = RemoteHeldInput()
        _ = held.press(.left, inside: inside)
        _ = held.press(.right, inside: inside)
        XCTAssertEqual(held.release(.right, nearest: inside).count, 1)
        XCTAssertEqual(held.buttons, [.left])
    }

    // MARK: - Losing focus

    func testLosingFocusLiftsKeysAndButtonsOnce() {
        var held = RemoteHeldInput()
        _ = held.key(0xE3, down: true, repeating: false, modifiers: [.meta])
        _ = held.press(.left, inside: inside)

        XCTAssertEqual(held.releaseAll(),
                       [up(0xE3), .pointerButton(button: .left, down: false, x: 0.25, y: 0.75)])
        XCTAssertEqual(held.releaseAll(), [], "there is nothing left to lift")

        // The physical releases arrive later, once the window can see them again.
        XCTAssertEqual(held.key(0xE3, down: false, repeating: false, modifiers: []), [])
        XCTAssertEqual(held.release(.left, nearest: inside), [])
    }

    // MARK: - Keys

    func testRepeatsAreForwardedAndNeedOneRelease() {
        var held = RemoteHeldInput()
        _ = held.key(0x04, down: true, repeating: false, modifiers: [])
        XCTAssertEqual(held.key(0x04, down: true, repeating: true, modifiers: []),
                       [.key(usage: 0x04, down: true, repeating: true, modifiers: [])])
        XCTAssertEqual(held.key(0x04, down: false, repeating: false, modifiers: []), [up(0x04)])
        XCTAssertTrue(held.keys.isEmpty)
    }

    func testCommandComingUpLiftsTheKeyWhoseReleaseAppKitKept() {
        // Cmd+C: AppKit reports C going down and never reports it coming up.
        var held = RemoteHeldInput()
        _ = held.key(0xE3, down: true, repeating: false, modifiers: [.meta])
        _ = held.key(0xE1, down: true, repeating: false, modifiers: [.meta, .shift])
        _ = held.key(0x06, down: true, repeating: false, modifiers: [.meta, .shift])

        XCTAssertEqual(held.key(0xE3, down: false, repeating: false, modifiers: [.shift]),
                       [up(0x06), .key(usage: 0xE3, down: false, repeating: false, modifiers: [.shift])])
        XCTAssertEqual(held.keys, [0xE1], "Shift is still down and reports its own release")
    }

    func testLettingGoOfOneShiftOfTwoIsARelease() {
        var held = RemoteHeldInput()
        XCTAssertTrue(held.isModifierPress(0xE1, flagSet: true))
        _ = held.key(0xE1, down: true, repeating: false, modifiers: [.shift])
        _ = held.key(0xE5, down: true, repeating: false, modifiers: [.shift])

        // The other Shift keeps the flag set, which used to read as a press.
        XCTAssertFalse(held.isModifierPress(0xE1, flagSet: true))
        XCTAssertFalse(held.isModifierPress(0xE5, flagSet: false))
        // Caps Lock is a state, and its flag is the whole truth about it.
        _ = held.key(0x39, down: true, repeating: false, modifiers: [.capsLock])
        XCTAssertTrue(held.isModifierPress(0x39, flagSet: true))
    }
}
