import AppKit
import XCTest
@testable import LanMessenger

/// The viewer's window, driven with made-up events. Never shown on screen.
@MainActor
final class RemoteInputCaptureTests: XCTestCase {

    private var records: [RemoteInputRecord] = []

    /// 400x200 around a square picture, so there is a 100pt bar on each side.
    private func makeView() -> (NSWindow, RemoteInputCaptureView) {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 400, height: 200),
                              styleMask: [.borderless], backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        let view = RemoteInputCaptureView(frame: NSRect(x: 0, y: 0, width: 400, height: 200))
        window.contentView = view
        view.remoteSize = CGSize(width: 1000, height: 1000)
        view.onRecords = { [weak self] in self?.records.append(contentsOf: $0) }
        view.isCapturing = true
        return (window, view)
    }

    private func mouse(_ type: NSEvent.EventType, _ x: CGFloat, _ y: CGFloat) throws -> NSEvent {
        try XCTUnwrap(NSEvent.mouseEvent(with: type, location: NSPoint(x: x, y: y),
                                         modifierFlags: [], timestamp: 0, windowNumber: 0,
                                         context: nil, eventNumber: 0, clickCount: 1, pressure: 1))
    }

    private func command(down: Bool) throws -> NSEvent {
        try XCTUnwrap(NSEvent.keyEvent(with: .flagsChanged, location: .zero,
                                       modifierFlags: down ? .command : [], timestamp: 0,
                                       windowNumber: 0, context: nil, characters: "",
                                       charactersIgnoringModifiers: "", isARepeat: false,
                                       keyCode: 0x37))
    }

    func testADragThatEndsInTheBarOrOutsideTheWindowStillEnds() throws {
        let (_, view) = makeView()
        view.mouseDown(with: try mouse(.leftMouseDown, 200, 100))
        view.mouseUp(with: try mouse(.leftMouseUp, 500, 50))
        XCTAssertEqual(records, [
            .pointerButton(button: .left, down: true, x: 0.5, y: 0.5),
            .pointerButton(button: .left, down: false, x: 1, y: 0.75),
        ])
    }

    func testAPressInTheBarSendsNothingEvenIfReleasedOnThePicture() throws {
        let (_, view) = makeView()
        view.mouseDown(with: try mouse(.leftMouseDown, 50, 100))
        view.mouseUp(with: try mouse(.leftMouseUp, 200, 100))
        XCTAssertTrue(records.isEmpty)
    }

    func testLeavingTheWindowLiftsWhatWasHeld() throws {
        // Cmd+Tab. The view stays its window's first responder all the way
        // through, so only the window and the app say that focus has gone.
        for (name, isWindow) in [(NSWindow.didResignKeyNotification, true),
                                 (NSApplication.didResignActiveNotification, false)] {
            records.removeAll()
            let (window, view) = makeView()
            view.flagsChanged(with: try command(down: true))
            view.mouseDown(with: try mouse(.leftMouseDown, 200, 100))
            NotificationCenter.default.post(name: name, object: isWindow ? window : nil)

            XCTAssertEqual(Array(records.suffix(2)), [
                .key(usage: 0xE3, down: false, repeating: false, modifiers: []),
                .pointerButton(button: .left, down: false, x: 0.5, y: 0.5),
            ], "\(name.rawValue)")
        }
    }

    func testLosingControlLiftsWhatWasHeld() throws {
        let (_, view) = makeView()
        view.flagsChanged(with: try command(down: true))
        view.isCapturing = false
        XCTAssertEqual(records.last, .key(usage: 0xE3, down: false, repeating: false, modifiers: []))
    }
}
