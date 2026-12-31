using LanMessenger.Core.Crypto;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSec.Cryptography;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LanMessenger.Tests;

// No failed read or write may cost a user their identity, contacts, queues or
// history. Everything here works in its own temp directory with its own key
// store. Mirrors DataSafetyTests.swift.
[TestClass]
public sealed class DataSafetyTests
{
    private string _dir = "";
    private string ConfigPath => Path.Combine(_dir, "config.json");
    private string HistoryPath => Path.Combine(_dir, "history.enc");
    private string PythonDir => Path.Combine(_dir, "python");

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"data-safety-{Guid.NewGuid():N}");
        Directory.CreateDirectory(PythonDir);
        StartupNotices.Take();
    }

    [TestCleanup]
    public void Cleanup()
    {
        Directory.Delete(_dir, recursive: true);
        StartupNotices.Take();
    }

    private ConfigStore OpenConfig() => new(_dir, PythonDir, retryDelays: [10]);

    private HistoryStore OpenHistory(KeyManager keys) =>
        new(new SafeFile(HistoryPath, retryDelays: [10]), keys, () => []);

    private string[] Kept(string name) =>
        Directory.GetFiles(_dir, name + ".unreadable-*").OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static MessageEntry Entry(string text, double time = 1) => new()
    {
        Sender = "Alice", Text = text, Incoming = true, Timestamp = time, MessageId = text,
    };

    private const string ContactsJson =
        """{"username":"Dave","contacts":[{"public_key_b64":"AAAA","username":"Alice","last_ip":"10.0.0.1"}],"pending_messages":[{"message_id":"m1","peer_public_key_b64":"AAAA","peer_username":"Alice","text":"unsent","timestamp":1}]}""";

    // ── Identity key ─────────────────────────────────────────────────────────

    private sealed class FakeKeyStorage(byte[]? raw = null) : IKeyStorage
    {
        public byte[]? Raw = raw;
        public Exception? ReadError, WriteError;
        public int Writes;
        public byte[]? Read() => ReadError is null ? Raw : throw ReadError;
        public void Add(byte[] raw) => Replace(raw);
        public void Replace(byte[] raw)
        {
            if (WriteError is not null) throw WriteError;
            Writes++;
            Raw = raw;
        }
    }

    private static byte[] NewRawKey()
    {
        using var key = Key.Create(KeyAgreementAlgorithm.X25519,
            new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        return key.Export(KeyBlobFormat.RawPrivateKey);
    }

    [TestMethod]
    public void AKeyIsCreatedOnlyWhenTheStoreHasNone()
    {
        var storage = new FakeKeyStorage();
        var keys = new KeyManager(storage);
        Assert.IsNull(keys.Failure);
        Assert.IsTrue(keys.CreatedKey);
        CollectionAssert.AreEqual(keys.PrivateKey.Export(KeyBlobFormat.RawPrivateKey), storage.Raw);

        var again = new KeyManager(storage);
        Assert.IsFalse(again.CreatedKey);
        Assert.AreEqual(keys.PublicKeyB64, again.PublicKeyB64);
    }

    [TestMethod]
    public void AKeyThatCannotBeReadIsLeftAlone()
    {
        var original = NewRawKey();
        var storage = new FakeKeyStorage(original) { ReadError = new CryptographicException("denied") };

        var keys = new KeyManager(storage);
        Assert.IsNotNull(keys.Failure);
        Assert.IsFalse(keys.CreatedKey);
        Assert.AreEqual(0, storage.Writes, "a new key was saved over one that could not be read");

        storage.ReadError = null;
        keys.Load();
        Assert.IsNull(keys.Failure);
        CollectionAssert.AreEqual(original, keys.PrivateKey.Export(KeyBlobFormat.RawPrivateKey));
    }

    [TestMethod]
    public void AKeyFileThatDoesNotDecryptIsLeftAlone()
    {
        var path = Path.Combine(_dir, "private.key.dpapi");
        foreach (var damaged in new[] { Array.Empty<byte>(), Encoding.ASCII.GetBytes("not a DPAPI blob") })
        {
            File.WriteAllBytes(path, damaged);
            Assert.IsNotNull(new KeyManager(new DpapiKeyStorage(path, [])).Failure);
            CollectionAssert.AreEqual(damaged, File.ReadAllBytes(path));
        }
    }

    [TestMethod]
    public void AKeyFileThatIsLockedIsLeftAlone()
    {
        var path = Path.Combine(_dir, "private.key.dpapi");
        var first = new KeyManager(new DpapiKeyStorage(path, []));
        Assert.IsNull(first.Failure);

        KeyManager keys;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            keys = new KeyManager(new DpapiKeyStorage(path, [10]));
            Assert.IsNotNull(keys.Failure);
        }
        keys.Load();
        Assert.AreEqual(first.PublicKeyB64, keys.PublicKeyB64);
    }

    [TestMethod]
    public void ANewKeyFileNeverReplacesOne()
    {
        var path = Path.Combine(_dir, "private.key.dpapi");
        var storage = new DpapiKeyStorage(path, []);
        var first = NewRawKey();
        storage.Add(first);
        Assert.ThrowsException<IOException>(() => storage.Add(NewRawKey()));
        CollectionAssert.AreEqual(first, storage.Read());

        var second = NewRawKey();
        storage.Replace(second);
        CollectionAssert.AreEqual(second, storage.Read());
        Assert.IsFalse(File.Exists(path + ".tmp"));
    }

    [TestMethod]
    public void AFailedImportKeepsTheOldKey()
    {
        var storage = new FakeKeyStorage();
        var keys = new KeyManager(storage);
        var before = keys.PublicKeyB64;
        storage.WriteError = new IOException("full");
        Assert.ThrowsException<IOException>(() => keys.ImportFromBase64(Convert.ToBase64String(NewRawKey())));
        Assert.AreEqual(before, keys.PublicKeyB64);
    }

    [TestMethod]
    public void TheSuiteNeverOpensTheRealKeyFile()
    {
        var storage = typeof(KeyManager)
            .GetField("_storage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(KeyManager.Shared);
        Assert.IsInstanceOfType(storage, typeof(VolatileKeyStorage));
    }

    // ── Config ───────────────────────────────────────────────────────────────

    [TestMethod]
    public void AnExistingConfigLoadsAndGetsABackup()
    {
        File.WriteAllText(ConfigPath, ContactsJson);
        var store = OpenConfig();
        Assert.IsFalse(store.IsFirstRun);
        Assert.AreEqual("Alice", store.Config.Contacts.Single().Username);
        Assert.AreEqual(ContactsJson, File.ReadAllText(ConfigPath), "loading must not rewrite the file");
        Assert.AreEqual(ContactsJson, File.ReadAllText(ConfigPath + ".bak"));
        Assert.AreEqual(0, StartupNotices.Take().Count);
    }

    [TestMethod]
    public void AConfigThatCannotBeOpenedIsNeverSavedOver()
    {
        File.WriteAllText(ConfigPath, ContactsJson);
        ConfigStore store;
        using (new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            store = OpenConfig();
            Assert.IsNotNull(store.LoadFailure);
            Assert.IsFalse(store.IsFirstRun);
            store.Config.Username = "Somebody";
            store.Save();
        }
        Assert.AreEqual(ContactsJson, File.ReadAllText(ConfigPath));
        store.Load();
        Assert.IsNull(store.LoadFailure);
        Assert.AreEqual("Dave", store.Config.Username);
    }

    [TestMethod]
    public void ADamagedConfigIsRestoredFromItsBackup()
    {
        File.WriteAllText(ConfigPath, ContactsJson);
        OpenConfig();
        foreach (var damaged in new[] { "{\"username\":\"Da", "", "null", "\0\0\0\0" })
        {
            File.WriteAllText(ConfigPath, damaged);
            var store = OpenConfig();
            Assert.AreEqual("Alice", store.Config.Contacts.Single().Username, $"after \"{damaged}\"");
            Assert.AreEqual("unsent", store.Config.PendingMessages.Single().Text);
            Assert.IsTrue(Kept("config.json").Any(f => File.ReadAllText(f) == damaged));
            Assert.AreEqual(1, StartupNotices.Take().Count);
        }
        Assert.AreEqual(ContactsJson, File.ReadAllText(ConfigPath), "the restored copy is back in place");
    }

    [TestMethod]
    public void ADamagedConfigWithoutABackupIsKept()
    {
        File.WriteAllText(ConfigPath, "not json");
        var store = OpenConfig();
        Assert.IsNull(store.LoadFailure);
        store.Save();
        Assert.AreEqual("not json", File.ReadAllText(Kept("config.json").Single()));
        Assert.AreEqual(1, StartupNotices.Take().Count);
    }

    [TestMethod]
    public void AMissingConfigIsRestoredFromItsBackup()
    {
        File.WriteAllText(ConfigPath, ContactsJson);
        OpenConfig();
        File.Delete(ConfigPath);
        var store = OpenConfig();
        Assert.IsFalse(store.IsFirstRun);
        Assert.AreEqual(1, store.Config.Contacts.Count);
    }

    [TestMethod]
    public void OneBadContactCostsOnlyThatContact()
    {
        const string json =
            """{"username":"Dave","last_update_check":"never","contacts":[{"public_key_b64":"AAAA","username":"Alice","last_ip":"10.0.0.1"},{"public_key_b64":"BBBB","username":7},null],"pending_files":null,"relay_enabled":true}""";
        File.WriteAllText(ConfigPath, json);
        var store = OpenConfig();
        Assert.AreEqual("Alice", store.Config.Contacts.Single().Username);
        Assert.AreEqual("Dave", store.Config.Username);
        Assert.IsTrue(store.Config.RelayEnabled);
        Assert.AreEqual(0, store.Config.PendingFiles.Count);
        Assert.AreEqual(json, File.ReadAllText(Kept("config.json").Single()));
        OpenConfig();
        Assert.AreEqual(1, Kept("config.json").Length, "the cleaned file was saved, so there is nothing left to keep");
    }

    [TestMethod]
    public void OneBadQueuedEditCostsOnlyThatEdit()
    {
        const string good = """{"record_id":"r1","peer_public_key_b64":"AAAA","op":"delete","target":"m1","at":1}""";
        var json = $$"""{"username":"Dave","pending_controls":[{{good}},{"record_id":7},null]}""";
        File.WriteAllText(ConfigPath, json);
        Assert.AreEqual("r1", OpenConfig().Config.PendingControls.Single().RecordId);
        Assert.AreEqual(json, File.ReadAllText(Kept("config.json").Single()));

        File.WriteAllText(ConfigPath, """{"username":"Dave","pending_controls":null}""");
        Assert.AreEqual(0, OpenConfig().Config.PendingControls.Count);
    }

    [TestMethod]
    public void CopiesOfUnreadableFilesAreLimited()
    {
        for (var i = 0; i < 9; i++)
        {
            File.WriteAllText(ConfigPath, $"damaged {i}");
            OpenConfig();
        }
        var copies = Kept("config.json").Select(File.ReadAllText).ToList();
        Assert.AreEqual(SafeFile.MaxKept, copies.Count);
        CollectionAssert.Contains(copies, "damaged 0", "the first copy is the one worth most");
        CollectionAssert.Contains(copies, "damaged 8");
    }

    [TestMethod]
    public void AFailedWriteLeavesThePreviousFile()
    {
        var file = new SafeFile(ConfigPath, []);
        Assert.IsTrue(file.Write(Encoding.UTF8.GetBytes("one")));
        using (new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.IsFalse(file.Write(Encoding.UTF8.GetBytes("two")));
        Assert.AreEqual("one", File.ReadAllText(ConfigPath));
        Assert.IsFalse(File.Exists(ConfigPath + ".tmp"));
        StringAssert.Contains(File.ReadAllText(LanLogger.LogPathFor(LanLogger.LogChannel.App)), "could not write config.json");
    }

    // ── History ──────────────────────────────────────────────────────────────

    private byte[] WriteHistory(string json, KeyManager keys, string? path = null)
    {
        var data = Encoding.UTF8.GetBytes(HistoryCrypto.EncryptHistory(Encoding.UTF8.GetBytes(json), keys.PrivateKey));
        File.WriteAllBytes(path ?? HistoryPath, data);
        return data;
    }

    [TestMethod]
    public void OneBadEntryCostsOnlyThatEntry()
    {
        var keys = new KeyManager(new FakeKeyStorage());
        const string good = """{"sender":"A","text":"hi","incoming":true,"timestamp":1,"status":"","read_receipt_sent":false}""";
        var original = WriteHistory(
            $$"""{"ip:10.0.0.1":[{{good}},{"sender":"A","text":7},null,{{good}}],"ip:10.0.0.2":"?","ip:10.0.0.3":[{{good}}]}""", keys);

        var store = OpenHistory(keys);
        Assert.AreEqual(2, store.Entries("ip:10.0.0.1").Count);
        Assert.AreEqual(1, store.Entries("ip:10.0.0.3").Count);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Kept("history.enc").Single()));
        Assert.IsTrue(store.Flush(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(2, OpenHistory(keys).History.Count);
        Assert.AreEqual(1, Kept("history.enc").Length);
    }

    [TestMethod]
    public void AHistoryOfAnotherKeyIsKept()
    {
        var original = WriteHistory("{}", new KeyManager(new FakeKeyStorage()));
        var store = OpenHistory(new KeyManager(new FakeKeyStorage()));
        Assert.IsNull(store.LoadFailure);
        store.Append(Entry("new"), "ip:1");
        store.Save();
        Assert.IsTrue(store.Flush(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Kept("history.enc").Single()));
    }

    [TestMethod]
    public void NothingIsLoadedOrSavedWithoutTheKey()
    {
        var storage = new FakeKeyStorage();
        var original = WriteHistory("""{"ip:1":[]}""", new KeyManager(storage));
        storage.ReadError = new CryptographicException("denied");

        var store = OpenHistory(new KeyManager(storage));
        Assert.IsNotNull(store.LoadFailure);
        store.Append(Entry("new"), "ip:1");
        store.Save();
        store.Flush(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(HistoryPath));
        Assert.AreEqual(0, Kept("history.enc").Length);
    }

    [TestMethod]
    public void FlushWritesTheNewestState()
    {
        var keys = new KeyManager(new FakeKeyStorage());
        var store = OpenHistory(keys);
        for (var i = 1; i <= 60; i++)
        {
            store.Append(Entry($"m{i}", i), "ip:1");
            store.Save();
        }
        Assert.IsTrue(store.Flush(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(Enumerable.Range(1, 60).Select(i => $"m{i}").ToList(),
            OpenHistory(keys).Entries("ip:1").Select(e => e.Text).ToList());

        // What an older version does with the file.
        var plaintext = HistoryCrypto.DecryptHistory(File.ReadAllText(HistoryPath), keys.PrivateKey);
        Assert.AreEqual(60, JsonSerializer.Deserialize<Dictionary<string, List<MessageEntry>>>(plaintext)!["ip:1"].Count);
    }

    [TestMethod]
    public void AFailedSaveIsTriedAgain()
    {
        var keys = new KeyManager(new FakeKeyStorage());
        WriteHistory("{}", keys);
        var store = OpenHistory(keys);
        store.Append(Entry("kept"), "ip:1");
        using (new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.Save();
            Assert.IsFalse(store.Flush(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(store.WhenSavedAsync().Result, "the relay's copy of a message is deleted on this answer");
        }
        Assert.IsTrue(store.WhenSavedAsync().Result);
        Assert.AreEqual("kept", OpenHistory(keys).Entries("ip:1").Single().Text);
    }

    // ── Startup ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void WithoutTheKeyNothingElseIsOpened()
    {
        var storage = new FakeKeyStorage { ReadError = new CryptographicException("denied") };
        var keys = new KeyManager(storage);
        var problem = StartupCheck.FirstProblem(keys, "key",
            () => throw new AssertFailedException("config opened without the key"),
            () => throw new AssertFailedException("history opened without the key"));
        Assert.IsNotNull(problem);

        storage.ReadError = null;
        problem.Retry();
        Assert.IsNull(StartupCheck.FirstProblem(keys, "key", OpenConfig, () => OpenHistory(keys)));
    }

    [TestMethod]
    public void AnUnreadableHistoryStopsTheStart()
    {
        var keys = new KeyManager(new FakeKeyStorage());
        WriteHistory("{}", keys);
        using var held = new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var problem = StartupCheck.FirstProblem(keys, "key", OpenConfig, () => OpenHistory(keys));
        StringAssert.Contains(problem!.Text, HistoryPath);
    }

    // ── Import from the Python app ───────────────────────────────────────────

    private void WritePython(KeyManager keys)
    {
        var key = Convert.ToBase64String(keys.PrivateKey.Export(KeyBlobFormat.RawPrivateKey));
        File.WriteAllText(Path.Combine(PythonDir, "config.json"),
            $$"""{"username":"Old Dave","private_key_b64":"{{key}}","contacts":[{"public_key_b64":"AAAA","username":"Alice","last_ip":"10.0.0.1"},{"public_key_b64":"BBBB","username":"Bob"},{"public_key_b64":"CCCC","username":"Carol","last_ip":5}]}""");
        WriteHistory("""{"ip:10.0.0.9":[{"sender":"Alice","text":"from python","incoming":true,"timestamp":1,"message_id":"p1","status":"","read_receipt_sent":false}]}""",
            keys, Path.Combine(PythonDir, "history.enc"));
    }

    [TestMethod]
    public void AnEarlySaveDoesNotHideThePythonApp()
    {
        WritePython(new KeyManager(new FakeKeyStorage()));
        var store = OpenConfig();
        store.Save();   // the username fallback used to do this first
        Assert.IsTrue(store.NeedsMigration);
    }

    [TestMethod]
    public void AnExistingUserIsNotAskedToImport()
    {
        WritePython(new KeyManager(new FakeKeyStorage()));
        File.WriteAllText(ConfigPath, ContactsJson);
        var store = OpenConfig();
        Assert.IsFalse(store.NeedsMigration);
        Assert.IsFalse(store.Config.PythonImportPending);
    }

    [TestMethod]
    public void TheImportQuestionSurvivesAQuit()
    {
        var python = new KeyManager(new FakeKeyStorage());
        WritePython(python);
        var first = OpenConfig();
        first.ImportPythonConfig();
        Assert.IsFalse(first.NeedsMigration);
        Assert.AreEqual("Old Dave", first.Config.Username);
        CollectionAssert.AreEqual(new[] { "Alice", "Bob", "Carol" },
            first.Config.Contacts.Select(c => c.Username).ToList(), "a missing field cost every contact");

        var second = OpenConfig();
        Assert.IsTrue(second.Config.PythonImportPending);
        Assert.AreEqual(Convert.ToBase64String(python.PrivateKey.Export(KeyBlobFormat.RawPrivateKey)), second.PythonPrivateKey());
        second.FinishPythonImport();
        Assert.IsFalse(OpenConfig().Config.PythonImportPending);
        Assert.IsFalse(File.ReadAllText(ConfigPath).Contains("python_import_pending"));
    }

    [TestMethod]
    public void ThePythonHistoryIsMergedUnderTheImportedKey()
    {
        var python = new KeyManager(new FakeKeyStorage());
        WritePython(python);
        var keys = new KeyManager(new FakeKeyStorage());
        var store = OpenHistory(keys);
        store.Append(Entry("new"), "ip:10.0.0.8");
        store.Save();

        keys.ImportFromBase64(OpenConfig().PythonPrivateKey()!);
        Assert.IsTrue(store.ImportPythonHistory(OpenConfig().PythonHistoryPath));
        store.Save();
        Assert.IsTrue(store.Flush(TimeSpan.FromSeconds(5)));

        var reopened = OpenHistory(keys);
        Assert.AreEqual("from python", reopened.Entries("ip:10.0.0.9").Single().Text);
        Assert.AreEqual("new", reopened.Entries("ip:10.0.0.8").Single().Text);
        Assert.AreEqual(0, Kept("history.enc").Length);
    }
}
