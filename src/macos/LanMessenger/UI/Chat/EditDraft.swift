/// The unsent draft that editing a sent message pushes out of the composer.
///
/// It is taken once, on the way into edit mode, and handed back once, on the way
/// out. Going straight from editing one message to editing another is still the
/// same stay in edit mode: what the composer shows then is the first message's
/// text, and storing that lost the draft. Windows has the same type.
struct EditDraft {
    private var displaced: String?

    var isEditing: Bool { displaced != nil }

    /// Call with whatever the composer holds before it is given the message.
    mutating func begin(composerText: String) {
        if displaced == nil { displaced = composerText }
    }

    /// What to put back in the composer, or nil if nothing was being edited and
    /// the composer should be left alone.
    mutating func end() -> String? {
        defer { displaced = nil }
        return displaced
    }
}
