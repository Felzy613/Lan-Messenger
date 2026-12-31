import Foundation

/// Why a file was not sent or not received, in the words its bubble shows.
/// The Windows app uses the same sentences (`FileBubbles.cs`).
enum FileFailure {
    static let missing        = "Not sent: the file could not be found"
    static let folder         = "Not sent: folders cannot be sent"
    static let notAFile       = "Not sent: this is not an ordinary file"
    static let tooLarge       = "Not sent: files over 2 GB cannot be sent"
    static let unreadable     = "Not sent: the file could not be opened"
    static let changed        = "Not sent: the file changed while it was being sent"

    static let connectionLost = "Not received: the connection was lost"
    static let incomplete     = "Not received: the file arrived incomplete"
    static let damaged        = "Not received: the file arrived damaged"
    static let notSaved       = "Not received: it could not be saved. Check disk space and the inbox folder"
}

/// What a transfer does to the bubble that stands for it.
///
/// A file has one bubble for its whole life, created when it is chosen and
/// found again by its id. Pure functions over one thread, because the same
/// change is made twice: to `HistoryStore` and to the copy the UI renders from.
enum FileBubbles {
    static let marker = "__FILE__:"

    /// Moves an outgoing file's bubble to `status`.
    ///
    /// Only out of a state that means "not sent yet". `MessageStatus.rank`
    /// cannot decide this: it refuses to put Failed over Queued, which is
    /// exactly the step a file that cannot be sent has to take, and a receipt
    /// may already have moved the bubble to Delivered before "Sent" gets here.
    @discardableResult
    static func setStatus(_ status: String, reason: String? = nil, id: String,
                          in entries: inout [MessageEntry]) -> Bool {
        guard let i = entries.firstIndex(where: { $0.messageId == id && !$0.incoming }),
              ["", MessageStatus.queued, MessageStatus.sending].contains(entries[i].status) else { return false }
        entries[i].status = status
        entries[i].fileError = reason
        return true
    }

    /// Follows a file that is sent again under a new id.
    @discardableResult
    static func rename(from old: String, to new: String, in entries: inout [MessageEntry]) -> Bool {
        guard let i = entries.firstIndex(where: { $0.messageId == old && !$0.incoming }) else { return false }
        entries[i].messageId = new
        return true
    }

    /// Gives an id to the "Queued" bubble an older version left for `path`.
    /// Those had none, so nothing could ever update them. False when there is
    /// no such bubble.
    static func adopt(path: String, id: String, in entries: inout [MessageEntry]) -> Bool {
        guard let i = entries.firstIndex(where: {
            $0.messageId == nil && !$0.incoming && !$0.deleted
                && $0.status == MessageStatus.queued && $0.text == marker + path
        }) else { return false }
        entries[i].messageId = id
        return true
    }

    /// The bubble for a file that did not arrive.
    ///
    /// Its path lies in a folder that never exists, so no view can open or
    /// preview an unrelated file that happens to have the same name. It is
    /// marked as read from the start: a read receipt for it would tell the
    /// sender that a file they lost had been seen.
    static func failedIncoming(filename: String, reason: String, id: String,
                               sender: String, inboxDir: URL, now: Date = Date()) -> MessageEntry {
        let path = inboxDir.appendingPathComponent(id).appendingPathComponent(filename).path
        return MessageEntry(sender: sender, text: marker + path, incoming: true,
                            timestamp: now.timeIntervalSince1970, messageId: id,
                            status: MessageStatus.failed, readReceiptSent: true, fileError: reason)
    }

    /// Drops the "did not arrive" bubble for `filename`: the sender has tried
    /// again, and a dropped connection may take several tries. Without this a
    /// file that got through on the third would leave two failures above it.
    @discardableResult
    static func clearFailedIncoming(filename: String, in entries: inout [MessageEntry]) -> Bool {
        let before = entries.count
        entries.removeAll {
            $0.incoming && $0.fileError != nil
                && ($0.text as NSString).lastPathComponent == filename
        }
        return entries.count != before
    }
}
