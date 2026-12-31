import Foundation

/// Ids of messages this device has already dealt with but no longer shows.
///
/// Re-delivery is normal: a sender keeps a message until it hears a receipt, and
/// a relay copy can turn up days after the LAN one. Duplicates used to be
/// recognised only by finding the id in history, so a message that had left
/// history (deleted here, its chat deleted, or pushed out by the 200-entry cap)
/// came back as new. An id is noted here at the moment it leaves, and also when
/// a sender withdraws a message that has not arrived yet.
///
/// Not a list of everything received: history is still the first place to look.
/// If an id were written here on receipt and the app died before history was
/// saved, the message would be lost and its re-send refused.
final class DeliveredLedger {

    static let shared = DeliveredLedger(
        fileURL: TestIsolation.isActive
            ? TestIsolation.scratchURL("delivered.json")
            : ConfigStore.shared.historyFileURL.deletingLastPathComponent()
                .appendingPathComponent("delivered.json"))

    /// Per peer, so one contact can only ever push out their own ids.
    static let maxPerPeer = 1000
    static let maxPeers = 500

    private struct Bucket: Codable {
        var ids: [String]
        /// Last use, so the longest-silent peer goes first past `maxPeers`.
        var at: Double
    }

    private let fileURL: URL
    private var buckets: [String: Bucket] = [:]

    init(fileURL: URL) {
        self.fileURL = fileURL
        if let data = try? Data(contentsOf: fileURL),
           let decoded = try? JSONDecoder().decode([String: Bucket].self, from: data) {
            buckets = decoded
        }
    }

    func contains(_ messageId: String, peer: String) -> Bool {
        buckets[peer]?.ids.contains(messageId) ?? false
    }

    func record(_ messageIds: [String], peer: String) {
        var bucket = buckets[peer] ?? Bucket(ids: [], at: 0)
        let known = Set(bucket.ids)
        let fresh = messageIds.filter { !known.contains($0) }
        guard !fresh.isEmpty else { return }
        bucket.ids = Array((bucket.ids + fresh).suffix(Self.maxPerPeer))
        bucket.at = Date().timeIntervalSince1970
        buckets[peer] = bucket
        while buckets.count > Self.maxPeers,
              let oldest = buckets.min(by: { $0.value.at < $1.value.at })?.key {
            buckets.removeValue(forKey: oldest)
        }
        // Written before the history it describes is saved: the other way
        // round, a crash in between brings the message back.
        guard let data = try? JSONEncoder().encode(buckets) else { return }
        try? data.write(to: fileURL, options: .atomic)
    }
}
