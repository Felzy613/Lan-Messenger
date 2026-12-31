import Foundation
import CryptoKit
import Security

enum KeyManagerError: LocalizedError {
    case keychainRead(OSStatus)
    case keychainWrite(OSStatus)
    case invalidKeyData

    var errorDescription: String? {
        switch self {
        case .keychainRead(let status):  return "Keychain read failed: \(Self.describe(status))"
        case .keychainWrite(let status): return "Keychain write failed: \(Self.describe(status))"
        case .invalidKeyData:            return "The key is not a valid 32-byte private key."
        }
    }

    private static func describe(_ status: OSStatus) -> String {
        let text = SecCopyErrorMessageString(status, nil) as String? ?? "unknown error"
        return "\(text) (\(status))"
    }
}

/// Where the raw 32-byte private key is kept.
protocol KeyStorage {
    /// Nil only when the store says for certain that it holds no key. Anything
    /// else that stops the key being read has to throw.
    func read() throws -> Data?
    /// Stores the first key. Must fail rather than replace one.
    func add(_ raw: Data) throws
    /// Replaces the key, or stores the first one. The old key has to survive a failure.
    func replace(_ raw: Data) throws
}

// Manages the X25519 private key in the macOS Keychain.
// The raw 32-byte private key is stored under a fixed service+account pair.
// Only the 32-byte raw representation is stored; the full key object is
// reconstructed on every load.
//
// The key is the user's identity and the only thing that opens their history.
// It used to be loaded with `try?`, so a locked Keychain or a denied prompt read
// as "no key yet": a new one was made and saved over the old. A key is now
// created only when the store says there is none.
final class KeyManager {

    // The Keychain is shared with the installed app, so a test run gets a key
    // of its own that is never stored. See TestIsolation.
    static let shared = KeyManager(
        storage: TestIsolation.isActive ? VolatileKeyStorage() : KeychainKeyStorage())

    private let storage: KeyStorage

    /// While `failure` is set this is a stand-in that nothing may be encrypted
    /// or announced with. `StartupCheck` keeps the app from getting that far.
    private(set) var privateKey = Curve25519.KeyAgreement.PrivateKey()

    /// Why the stored key could not be used, or nil when it is loaded.
    private(set) var failure: String?

    /// True when this launch had to make a new key.
    private(set) var createdKey = false

    init(storage: KeyStorage) {
        self.storage = storage
        load()
    }

    /// Loads the key, or creates the first one. Safe to call again after a failure.
    func load() {
        do {
            if let raw = try storage.read() {
                guard let stored = try? Curve25519.KeyAgreement.PrivateKey(rawRepresentation: raw) else {
                    throw KeyManagerError.invalidKeyData
                }
                privateKey = stored
            } else {
                let fresh = Curve25519.KeyAgreement.PrivateKey()
                try storage.add(fresh.rawRepresentation)
                privateKey = fresh
                createdKey = true
                NetLogger.info("Keys", "no identity key stored; created one")
            }
            failure = nil
        } catch {
            failure = error.localizedDescription
            NetLogger.error("Keys", "identity key unavailable: \(error.localizedDescription)")
        }
    }

    var publicKeyB64: String {
        privateKey.publicKey.rawRepresentation.base64EncodedString()
    }

    var publicKeyData: Data {
        privateKey.publicKey.rawRepresentation
    }

    // Replaces the stored key (used during Python config migration).
    func replaceKey(_ newKey: Curve25519.KeyAgreement.PrivateKey) throws {
        try storage.replace(newKey.rawRepresentation)
        privateKey = newKey
        failure = nil
    }

    // Import from a raw 32-byte base64 string (Python config.json migration).
    func importFromBase64(_ b64: String) throws {
        guard let rawData = Data(base64Encoded: b64),
              rawData.count == 32 else {
            throw KeyManagerError.invalidKeyData
        }
        let key = try Curve25519.KeyAgreement.PrivateKey(rawRepresentation: rawData)
        try replaceKey(key)
    }
}

// MARK: - Keychain

struct KeychainKeyStorage: KeyStorage {

    private let item: [CFString: Any] = [
        kSecClass:       kSecClassGenericPassword,
        kSecAttrService: "com.dave.lanmessenger",
        kSecAttrAccount: "privateKey",
    ]

    func read() throws -> Data? {
        var query = item
        query[kSecReturnData] = true
        query[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else {
            throw KeyManagerError.keychainRead(status)
        }
        return data
    }

    // No delete first: if an item turns out to exist after all, SecItemAdd
    // answers errSecDuplicateItem and it stays as it is.
    func add(_ raw: Data) throws {
        var query = item
        query[kSecValueData] = raw
        let status = SecItemAdd(query as CFDictionary, nil)
        guard status == errSecSuccess else { throw KeyManagerError.keychainWrite(status) }
    }

    func replace(_ raw: Data) throws {
        let status = SecItemUpdate(item as CFDictionary, [kSecValueData: raw] as CFDictionary)
        if status == errSecItemNotFound { return try add(raw) }
        guard status == errSecSuccess else { throw KeyManagerError.keychainWrite(status) }
    }
}

/// Holds the key in memory only.
final class VolatileKeyStorage: KeyStorage {
    private var raw: Data?
    func read() throws -> Data? { raw }
    func add(_ raw: Data) throws { self.raw = raw }
    func replace(_ raw: Data) throws { self.raw = raw }
}
