import Foundation

// At most one keyframe a second, and never a lost request.
//
// A damaged picture stays damaged until the next IDR, so somebody has to ask
// for one: the viewer when its decoder stalls, and the host itself when it had
// to drop a frame that later ones were predicted from. An IDR is also the
// largest thing on the link, so asking on every fault turns a moment of
// congestion into a stream of nothing but keyframes.
//
// So a request inside the interval is delayed, not refused. The decoder and the
// presenter ask only once per stall — a refused request is never repeated, and
// the picture would stay broken.
//
// Pure, with the clock passed in, so the schedule is asserted rather than waited
// out. Mirror of KeyframeRequestLimiter.cs.
struct KeyframeRequestLimiter {

    static let interval: TimeInterval = 1.0

    private var lastTakenAt: TimeInterval = -.infinity
    private(set) var isPending = false

    /// Notes that a keyframe is needed. Returns how long to wait before calling
    /// `takeDue`, or nil when an earlier request is already waiting.
    mutating func request(at now: TimeInterval) -> TimeInterval? {
        guard !isPending else { return nil }
        isPending = true
        return max(0, lastTakenAt + Self.interval - now)
    }

    /// True once, when a noted request may go out.
    mutating func takeDue(at now: TimeInterval) -> Bool {
        // The millisecond absorbs rounding between the delay handed out above
        // and the clock read when it expires.
        guard isPending, now - lastTakenAt >= Self.interval - 0.001 else { return false }
        isPending = false
        lastTakenAt = now
        return true
    }
}
