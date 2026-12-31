import Foundation

/// Text written by a person, kept apart from the records the app itself stores
/// in the same field.
///
/// History keeps attachments and screen-sharing records as ordinary messages
/// whose `text` starts with a marker, so the stored format never had to change.
/// Only this app may write those. Text that arrives from a peer, or that the
/// user types, goes through here first; otherwise a peer can invent a "you
/// stopped sharing your screen" record, or an attachment that points at any path
/// it likes. The C# twin is MessageBody.cs and the two must agree.
enum MessageBody {
    static let markers = ["__FILE__:", "__REMOTE__:", "__CTRL__:"]

    /// Far beyond anything typed, and still quick to lay out. A frame can carry
    /// 50 MiB, and a message that size froze the thread and the sidebar at every
    /// launch, because it is saved.
    static let maxReceivedLength = 262_144
    static let maxReceivedPreviewLength = 512
    static let cutNotice = "\n[Message cut here: it was too long]"

    // Compared as bytes: `hasPrefix` matches whole characters, so a combining
    // accent after the marker hides it here but not from Windows.
    static func hasMarker(_ text: String) -> Bool {
        markers.contains { text.utf8.starts(with: $0.utf8) }
    }

    /// `text`, never readable as one of the app's own records.
    ///
    /// The guard is a plain space. Released Windows builds compare markers with
    /// culture rules, which skip zero-width characters, so an invisible one
    /// would not protect them.
    static func plain(_ text: String) -> String {
        hasMarker(text) ? " " + text : text
    }

    /// Message text from a peer, by any route.
    static func received(_ text: String) -> String {
        plain(cut(text, to: maxReceivedLength, notice: cutNotice))
    }

    /// The optional, unencrypted reply fields.
    static func receivedPreview(_ text: String?) -> String? {
        text.map { plain(cut($0, to: maxReceivedPreviewLength, notice: "…")) }
    }

    // UTF-16 units, so both platforms cut at the same place.
    private static func cut(_ text: String, to limit: Int, notice: String) -> String {
        let units = text.utf16
        guard let end = units.index(units.startIndex, offsetBy: limit, limitedBy: units.endIndex),
              end != units.endIndex else { return text }
        // Never between the two halves of a surrogate pair.
        let last = units.index(before: end)
        let safe = UTF16.isLeadSurrogate(units[last]) ? last : end
        return String(text[..<safe]) + notice
    }
}
