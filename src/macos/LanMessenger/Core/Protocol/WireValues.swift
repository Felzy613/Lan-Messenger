import Foundation

// Values a peer puts in a packet that something here later trusts: a date that
// gets formatted, an id that becomes part of a file name. Anybody on the LAN can
// send any JSON, so both are checked on arrival. The C# twin is WireValues.cs and
// the two must accept the same set.

/// Unix seconds as they arrive in `timestamp`, `edited_at` and relay records.
///
/// A bad one is not a cosmetic problem. Windows threw while formatting
/// `1e300`, which broke the conversation list at every launch afterwards, and an
/// infinite one makes every later history save fail.
enum WireTimestamp {
    /// 1 January 2100, in Unix seconds.
    static let latest: Double = 4_102_444_800

    // NaN and the infinities fail these comparisons by themselves.
    static func isValid(_ seconds: Double) -> Bool {
        seconds >= 0 && seconds <= latest
    }

    /// `seconds`, or `fallback` when it is not a usable date.
    static func usable(_ seconds: Double, else fallback: Double) -> Double {
        isValid(seconds) ? seconds : fallback
    }
}

/// `message_id` and `transfer_id`: 32 lowercase hex characters. Every version
/// ever shipped generates them that way, and the relay Worker requires it.
enum WireID {
    // Bytes rather than `Character.isHexDigit`, which also accepts the
    // fullwidth digits and would disagree with the C# twin.
    static func isValid(_ id: String) -> Bool {
        id.utf8.count == 32 && id.utf8.allSatisfy {
            (UInt8(ascii: "0")...UInt8(ascii: "9")).contains($0)
                || (UInt8(ascii: "a")...UInt8(ascii: "f")).contains($0)
        }
    }
}
