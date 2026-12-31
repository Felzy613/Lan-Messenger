import XCTest
@testable import LanMessenger

final class KeyframeRequestLimiterTests: XCTestCase {

    func testTheFirstRequestGoesOutAtOnce() {
        var limiter = KeyframeRequestLimiter()
        XCTAssertEqual(limiter.request(at: 100), 0)
        XCTAssertTrue(limiter.takeDue(at: 100))
        XCTAssertFalse(limiter.takeDue(at: 100), "one request is one keyframe")
    }

    func testARequestInsideTheIntervalIsDelayedNotLost() throws {
        // The decoder asks once per stall and never again, so a refusal here
        // would leave the picture broken until something else asked.
        var limiter = KeyframeRequestLimiter()
        _ = limiter.request(at: 100)
        _ = limiter.takeDue(at: 100)

        let wait = try XCTUnwrap(limiter.request(at: 100.25))
        XCTAssertEqual(wait, 0.75, accuracy: 0.0001)
        XCTAssertFalse(limiter.takeDue(at: 100.5))
        XCTAssertTrue(limiter.takeDue(at: 100.25 + wait))
    }

    func testABurstOfFaultsIsOneRequest() {
        var limiter = KeyframeRequestLimiter()
        _ = limiter.request(at: 100)
        _ = limiter.takeDue(at: 100)
        XCTAssertNotNil(limiter.request(at: 100.1))
        XCTAssertNil(limiter.request(at: 100.2))
        XCTAssertNil(limiter.request(at: 100.3))
        XCTAssertTrue(limiter.takeDue(at: 101))
        XCTAssertFalse(limiter.takeDue(at: 102))
    }
}
