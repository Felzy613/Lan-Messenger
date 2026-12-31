using LanMessenger.Core.Persistence;
using LanMessenger.Core.Services;
using NSec.Cryptography;
using System.Security.Cryptography;

namespace LanMessenger.Core.Crypto;

/// <summary>Where the raw 32-byte private key is kept.</summary>
public interface IKeyStorage
{
    /// <summary>
    /// Null only when the store holds no key for certain. Anything else that
    /// stops the key being read has to throw.
    /// </summary>
    byte[]? Read();
    /// <summary>Stores the first key. Must fail rather than replace one.</summary>
    void Add(byte[] raw);
    /// <summary>Replaces the key. The old one has to survive a failure.</summary>
    void Replace(byte[] raw);
}

// Manages the X25519 private key, protected by DPAPI (CurrentUser scope).
// Key is stored at %APPDATA%\LanMessenger\private.key.dpapi
// The raw 32-byte private key is DPAPI-encrypted on disk; reconstructed on every load.
//
// The key is the user's identity and the only thing that opens their history.
// Any failure to load it used to read as "no key yet": a new one was made and
// written over the old. A key is now created only when there is no file.
public sealed class KeyManager
{
    private static readonly X25519 _algorithm = KeyAgreementAlgorithm.X25519;

    // The key file belongs to the installed app, so a test run gets a key of
    // its own that is never stored. See TestIsolation.
    public static KeyManager Shared { get; } = new(
        TestIsolation.IsActive ? new VolatileKeyStorage() : new DpapiKeyStorage(DpapiKeyStorage.DefaultPath));

    private readonly IKeyStorage _storage;

    /// <summary>
    /// While <see cref="Failure"/> is set this is a stand-in that nothing may be
    /// encrypted or announced with. <c>StartupCheck</c> keeps the app from
    /// getting that far.
    /// </summary>
    public Key PrivateKey { get; private set; } = NewKey();

    /// <summary>Why the stored key could not be used, or null when it is loaded.</summary>
    public string? Failure { get; private set; }

    /// <summary>True when this launch had to make a new key.</summary>
    public bool CreatedKey { get; private set; }

    public KeyManager(IKeyStorage storage)
    {
        _storage = storage;
        Load();
    }

    /// <summary>Loads the key, or creates the first one. Safe to call again after a failure.</summary>
    public void Load()
    {
        try
        {
            if (_storage.Read() is { } raw)
            {
                PrivateKey = Import(raw);
            }
            else
            {
                var fresh = NewKey();
                _storage.Add(fresh.Export(KeyBlobFormat.RawPrivateKey));
                PrivateKey = fresh;
                CreatedKey = true;
                LanLogger.Info("Keys", "no identity key stored; created one");
            }
            Failure = null;
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            LanLogger.Error("Keys", $"identity key unavailable: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public string PublicKeyB64 =>
        Convert.ToBase64String(PrivateKey.PublicKey.Export(KeyBlobFormat.RawPublicKey));

    public byte[] PublicKeyBytes =>
        PrivateKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);

    // Import a raw 32-byte key from base64 (Python config.json migration).
    public void ImportFromBase64(string b64)
    {
        byte[] raw = Convert.FromBase64String(b64);
        var key = Import(raw);
        _storage.Replace(raw);
        PrivateKey = key;
        Failure = null;
    }

    private static Key NewKey() => Key.Create(_algorithm,
        new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });

    private static Key Import(byte[] raw)
    {
        if (raw.Length != 32) throw new ArgumentException("The key is not a valid 32-byte private key.");
        return Key.Import(_algorithm, raw, KeyBlobFormat.RawPrivateKey,
            new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
    }
}

public sealed class DpapiKeyStorage(string path, int[]? retryDelays = null) : IKeyStorage
{
    public static string DefaultPath { get; } = Path.Combine(AppDataFolder.Location, "private.key.dpapi");

    public byte[]? Read()
    {
        if (!SafeFile.TryRead(path, retryDelays, out var data, out var reason)) throw new IOException(reason);
        return data is null ? null : ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
    }

    public void Add(byte[] raw) => Save(raw, overwrite: false);

    public void Replace(byte[] raw) => Save(raw, overwrite: true);

    private void Save(byte[] raw, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SafeFile.WriteAtomically(path,
            ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser), overwrite);
    }
}

/// <summary>Holds the key in memory only.</summary>
public sealed class VolatileKeyStorage : IKeyStorage
{
    private byte[]? _raw;
    public byte[]? Read() => _raw;
    public void Add(byte[] raw) => _raw = raw;
    public void Replace(byte[] raw) => _raw = raw;
}
