import Foundation

// What the viewer has pressed on the remote machine and not yet let go.
//
// Every key and button the viewer sends down has to be sent up again, or the
// host keeps holding it: a drag that never ends, or Command stuck on somebody
// else's Mac. The viewer's own window cannot be relied on to see the release —
// the pointer has left the picture, another app has taken the keyboard, or the
// system kept the event for itself.
//
// So the rule is about pairs rather than about positions:
//
//  * a press outside the picture is not a press on the remote machine, and
//    neither is the release that belongs to it, wherever that lands;
//  * the release of a press that WAS sent is always sent.
//
// Pure, so it is testable without a window. Mirror of RemoteHeldInput.cs.
struct RemoteHeldInput {

    struct Point: Equatable {
        var x: Float
        var y: Float
    }

    private(set) var keys: Set<UInt16> = []
    private(set) var buttons: Set<RemotePointerButton> = []
    private var lastPoint = Point(x: 0.5, y: 0.5)

    /// Both Command (or Windows) keys, as HID usages.
    private static let metaUsages: Set<UInt16> = [0xE3, 0xE7]
    /// Every modifier, left and right, and Caps Lock, which AppKit reports as a
    /// state rather than as a press and a release.
    private static let modifierUsages: Set<UInt16> = Set(0xE0...0xE7).union([0x39])

    // MARK: - Pointer

    /// `inside` is nil for a point in the letterbox bars, which produces nothing.
    mutating func move(inside: Point?) -> [RemoteInputRecord] {
        guard let inside else { return [] }
        lastPoint = inside
        return [.pointerMove(x: inside.x, y: inside.y)]
    }

    mutating func press(_ button: RemotePointerButton, inside: Point?) -> [RemoteInputRecord] {
        guard let inside else { return [] }
        lastPoint = inside
        buttons.insert(button)
        return [.pointerButton(button: button, down: true, x: inside.x, y: inside.y)]
    }

    /// `nearest` is the pointer clamped onto the picture. Clamping is right here
    /// and wrong for a press: the button is already down on the remote machine
    /// and has to come up somewhere, and the edge the user dragged past is where
    /// they were heading.
    mutating func release(_ button: RemotePointerButton, nearest: Point) -> [RemoteInputRecord] {
        guard buttons.remove(button) != nil else { return [] }
        lastPoint = nearest
        return [.pointerButton(button: button, down: false, x: nearest.x, y: nearest.y)]
    }

    // MARK: - Keyboard

    /// Whether a modifier's flags-changed event is a press.
    ///
    /// The flag covers both keys of a pair. With both Shifts down, letting go of
    /// one leaves the flag set, which read as a second press: that Shift was
    /// never sent up, and the host went on typing capitals.
    func isModifierPress(_ usage: UInt16, flagSet: Bool) -> Bool {
        flagSet && (usage == 0x39 || !keys.contains(usage))
    }

    mutating func key(_ usage: UInt16, down: Bool, repeating: Bool,
                      modifiers: RemoteInputModifiers) -> [RemoteInputRecord] {
        if down {
            keys.insert(usage)
            return [.key(usage: usage, down: true, repeating: repeating, modifiers: modifiers)]
        }
        guard keys.remove(usage) != nil else { return [] }

        var records: [RemoteInputRecord] = []
        // AppKit does not deliver the key-up of a key pressed with Command held,
        // so after Cmd+C the host would hold C until it was next pressed.
        // Command coming up is the last moment that is visible from here.
        if Self.metaUsages.contains(usage), keys.isDisjoint(with: Self.metaUsages) {
            records = lift(keys.subtracting(Self.modifierUsages))
        }
        records.append(.key(usage: usage, down: false, repeating: false, modifiers: modifiers))
        return records
    }

    // MARK: - Letting go

    /// Everything still held, released. For when this window stops being able to
    /// see the releases for itself: it lost focus, control was taken back, or it
    /// is closing.
    mutating func releaseAll() -> [RemoteInputRecord] {
        var records = lift(keys)
        for button in buttons.sorted(by: { $0.rawValue < $1.rawValue }) {
            records.append(.pointerButton(button: button, down: false,
                                          x: lastPoint.x, y: lastPoint.y))
        }
        buttons.removeAll()
        return records
    }

    private mutating func lift(_ usages: Set<UInt16>) -> [RemoteInputRecord] {
        keys.subtract(usages)
        return usages.sorted().map {
            .key(usage: $0, down: false, repeating: false, modifiers: [])
        }
    }
}
