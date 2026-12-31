import XCTest
import AVFoundation
import SwiftUI
@testable import LanMessenger

// Deliberately no `import AVKit`: that would link the framework into the test
// bundle and hide the fault this file exists for.
@MainActor
final class MediaPreviewTests: XCTestCase {

    /// Clicking a video crashed the app. SwiftUI's VideoPlayer looks AVKit up at
    /// run time, and nothing kept the framework linked. Laying the real preview
    /// out is what crashed, so do exactly that; the test process dies if it
    /// comes back.
    func testTheVideoPreviewLaysOutWithTheRealPlayerView() {
        XCTAssertNotNil(NSClassFromString("AVPlayerView"), "AVKit is not linked into the app")

        let sheet = MediaPreviewSheet(url: URL(fileURLWithPath: "/nonexistent.mov"),
                                      kind: .video, filename: "nonexistent.mov", player: AVPlayer())
        let host = NSHostingView(rootView: sheet)
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 800, height: 600),
                              styleMask: [.titled], backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        window.contentView = host
        host.layoutSubtreeIfNeeded()

        let player = host.firstDescendant { $0.className == "AVPlayerView" }
        XCTAssertNotNil(player, "the preview shows no player view")
        XCTAssertGreaterThan(player?.frame.width ?? 0, 700, "the film should fill the window")
        XCTAssertGreaterThan(player?.frame.height ?? 0, 500, "the film should fill the window")
    }

    /// The panel only leaves the screen when it is closed, and SwiftUI runs no
    /// onDisappear for that, so the sound went on.
    func testClosingThePreviewStopsTheFilm() {
        let player = AVPlayer(playerItem: AVPlayerItem(url: URL(fileURLWithPath: "/nonexistent.mov")))
        let panel = MediaPreviewPanel(contentRect: NSRect(x: 0, y: 0, width: 100, height: 100),
                                      styleMask: [.titled, .closable], backing: .buffered, defer: true)
        panel.player = player
        let released = expectation(description: "the owner is told to let go of the panel")
        panel.onClose = { released.fulfill() }
        player.play()
        XCTAssertNotNil(player.currentItem)

        panel.cancelOperation(nil)   // Escape; the red button and Close land in the same place

        XCTAssertEqual(player.rate, 0)
        XCTAssertNil(player.currentItem)
        wait(for: [released], timeout: 2)
    }
}

extension NSView {
    func firstDescendant(where matches: (NSView) -> Bool) -> NSView? {
        for view in subviews {
            if matches(view) { return view }
            if let found = view.firstDescendant(where: matches) { return found }
        }
        return nil
    }
}
