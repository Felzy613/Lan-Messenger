import Foundation

/// Limits what inbound TCP connections can hold.
///
/// Anybody on the LAN can open connections, and each one costs a descriptor, a
/// thread and whatever the frame it announces needs. About 70 silent ones used
/// to be enough to stop the Mac sending or receiving anything.
///
/// A new connection is let in and the one quiet for longest is hung up, rather
/// than the new one being refused. A real peer coming back online opens one
/// short connection per queued message and receipt, so a refusal would lose
/// messages its sender believes it sent, while the longest-quiet connection is
/// almost never one that anybody is using. The C# twin is InboundConnectionGate.cs.
final class InboundConnectionGate {

    /// One open connection. Belongs to the thread reading it.
    final class Slot {
        let address: String
        fileprivate let hangUp: () -> Void
        fileprivate var lastFrame: UInt64
        fileprivate var evicted = false
        fileprivate var readingLargeFrame = false

        fileprivate init(address: String, now: UInt64, hangUp: @escaping () -> Void) {
            self.address = address
            self.lastFrame = now
            self.hangUp = hangUp
        }
    }

    /// Room for a full history's worth of receipts arriving at once, and still
    /// half of the 256 descriptors a Mac app gets.
    static let maxTotal = 128
    static let maxPerAddress = 64
    /// Hung up but not yet closed. Normally none; this is what finally refuses.
    static let maxClosing = 32

    /// Ordinary frames are far smaller. Each of these can grow to 50 MiB, so only
    /// a few may be on their way in at a time.
    static let largeFrame = 1024 * 1024
    static let maxLargeFrames = 4
    static let maxLargeFramesPerAddress = 2

    /// How long a frame of `length` bytes may take to arrive: a minute, plus
    /// enough for a link as slow as 64 KiB a second.
    static func timeAllowed(forFrameOf length: Int) -> TimeInterval {
        60 + Double(length) / 65_536
    }

    private let maxTotal: Int
    private let maxPerAddress: Int
    private let maxClosing: Int
    private let lock = NSLock()
    private var open: [Slot] = []
    private var closing = 0
    // A counter rather than a clock: only the order matters.
    private var clock: UInt64 = 0
    private var evictedSinceLog = 0
    private var lastLog = Date.distantPast

    init(maxTotal: Int = InboundConnectionGate.maxTotal,
         maxPerAddress: Int = InboundConnectionGate.maxPerAddress,
         maxClosing: Int = InboundConnectionGate.maxClosing) {
        self.maxTotal = maxTotal
        self.maxPerAddress = maxPerAddress
        self.maxClosing = maxClosing
    }

    var openCount: Int {
        lock.lock(); defer { lock.unlock() }
        return open.count
    }

    /// Admits a connection, hanging up another if there is no room, or returns
    /// nil if this one has to be closed instead.
    ///
    /// `hangUp` must wake the thread reading the connection without closing the
    /// descriptor. It is never called after `release`, so it cannot reach a
    /// descriptor that has been closed, reused, or handed to a media session.
    func admit(address: String, hangUp: @escaping () -> Void) -> Slot? {
        lock.lock(); defer { lock.unlock() }
        var counts: [String: Int] = [:]
        for slot in open { counts[slot.address, default: 0] += 1 }

        var victim: Slot?
        if counts[address, default: 0] >= maxPerAddress {
            victim = quietest { $0.address == address }
        } else if open.count >= maxTotal {
            // Whoever holds the most pays, so one host cannot push out another.
            let most = counts.values.max()
            victim = quietest { counts[$0.address] == most }
        }
        if let victim {
            guard closing < maxClosing else { return nil }
            victim.evicted = true
            closing += 1
            open.removeAll { $0 === victim }
            victim.hangUp()
            noteEviction(of: victim.address)
        }

        clock += 1
        let slot = Slot(address: address, now: clock, hangUp: hangUp)
        open.append(slot)
        return slot
    }

    /// A whole frame arrived, so this connection is in use.
    func frameArrived(on slot: Slot) {
        lock.lock(); defer { lock.unlock() }
        clock += 1
        slot.lastFrame = clock
    }

    /// Gives the slot back. Call before closing the descriptor or handing it on.
    /// False means the connection has already been hung up.
    @discardableResult
    func release(_ slot: Slot) -> Bool {
        lock.lock(); defer { lock.unlock() }
        if slot.evicted {
            closing -= 1
            return false
        }
        open.removeAll { $0 === slot }
        return true
    }

    /// Asks to read a frame longer than `largeFrame`. Pair with `endLargeFrame`.
    func beginLargeFrame(on slot: Slot) -> Bool {
        lock.lock(); defer { lock.unlock() }
        let reading = open.filter(\.readingLargeFrame)
        guard reading.count < Self.maxLargeFrames,
              reading.filter({ $0.address == slot.address }).count < Self.maxLargeFramesPerAddress
        else { return false }
        slot.readingLargeFrame = true
        return true
    }

    func endLargeFrame(on slot: Slot) {
        lock.lock(); defer { lock.unlock() }
        slot.readingLargeFrame = false
    }

    private func quietest(_ matches: (Slot) -> Bool) -> Slot? {
        open.filter(matches).min { $0.lastFrame < $1.lastFrame }
    }

    // At most one line every ten seconds: a flood must not also flush the log.
    private func noteEviction(of address: String) {
        evictedSinceLog += 1
        guard Date().timeIntervalSince(lastLog) > 10 else { return }
        NetLogger.warn("Net", "too many inbound connections (\(open.count + 1) open) — hung up \(evictedSinceLog), last from \(address)")
        lastLog = Date()
        evictedSinceLog = 0
    }
}
