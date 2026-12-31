import XCTest
import SwiftUI
@testable import LanMessenger

// The unsent draft has to survive editing a sent message. Mirrors EditDraftTests.cs.
final class EditDraftTests: XCTestCase {

    func testTheDraftComesBackAfterAnEdit() {
        var draft = EditDraft()
        draft.begin(composerText: "half a thought")
        XCTAssertTrue(draft.isEditing)
        XCTAssertEqual(draft.end(), "half a thought")
        XCTAssertFalse(draft.isEditing)
    }

    /// The reported fault: the second edit stored the first message's text over
    /// the draft, which then came back as an unsent message.
    func testGoingFromOneEditToAnotherKeepsTheDraft() {
        var draft = EditDraft()
        draft.begin(composerText: "half a thought")
        draft.begin(composerText: "the text of message A")
        XCTAssertEqual(draft.end(), "half a thought")
    }

    func testAnEmptyDraftComesBackEmpty() {
        var draft = EditDraft()
        draft.begin(composerText: "")
        draft.begin(composerText: "the text of message A")
        XCTAssertEqual(draft.end(), "")
    }

    /// Nothing was displaced, so there is nothing to put back: nil, not "",
    /// which would wipe whatever is being typed.
    func testLeavingWithoutHavingEnteredChangesNothing() {
        var draft = EditDraft()
        XCTAssertNil(draft.end())
        draft.begin(composerText: "one")
        _ = draft.end()
        XCTAssertNil(draft.end())
    }
}

@MainActor
final class ComposerUndoTests: XCTestCase {

    private final class Box: ObservableObject { @Published var text = "" }
    private struct Host: View {
        @ObservedObject var box: Box
        var body: some View {
            ComposerTextEditor(text: $box.text, contentHeight: .constant(36), onSubmit: {})
        }
    }

    private func makeField(_ box: Box) throws -> (NSWindow, PastingTextView) {
        let host = NSHostingView(rootView: Host(box: box))
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 300, height: 60),
                              styleMask: [.titled], backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        window.contentView = host
        host.layoutSubtreeIfNeeded()
        let field = try XCTUnwrap(host.firstDescendant { $0 is PastingTextView } as? PastingTextView)
        window.makeFirstResponder(field)
        return (window, field)
    }

    private func spin() { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }

    /// ⌘Z sends undo: down the responder chain, so send that rather than asking
    /// the undo manager directly.
    func testCommandZTakesBackWhatWasTyped() throws {
        let box = Box()
        let (window, field) = try makeField(box)
        field.insertText("hello", replacementRange: field.selectedRange())
        spin()
        XCTAssertEqual(box.text, "hello")

        XCTAssertTrue(window.tryToPerform(Selector(("undo:")), with: nil))
        XCTAssertEqual(field.string, "")
        XCTAssertEqual(box.text, "", "the draft has to follow the field")
    }

    /// Sending empties the box. Undo must not bring the sent message back as an
    /// unsent one.
    func testUndoStopsAtTextTheAppPutThere() throws {
        let box = Box()
        let (_, field) = try makeField(box)
        field.insertText("hello", replacementRange: field.selectedRange())
        spin()
        XCTAssertEqual(field.undoManager?.canUndo, true)

        box.text = ""
        spin()
        XCTAssertEqual(field.string, "")
        XCTAssertEqual(field.undoManager?.canUndo, false)
    }
}

@MainActor
final class ContactRemovalTests: XCTestCase {
    /// The same words as Windows; ContactRemovalTests.cs pins them there.
    func testTheWarningSaysWhatWillBeLost() {
        XCTAssertEqual(
            ContactsView.removalWarning(name: "Sam"),
            "Sam will be removed from your contacts, and all your messages with them will be "
                + "removed from this device. This cannot be undone.")
    }
}
