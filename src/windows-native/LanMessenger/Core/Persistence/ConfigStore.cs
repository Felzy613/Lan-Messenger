using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Services;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LanMessenger.Core.Persistence;

public sealed class ContactConfig
{
    [JsonPropertyName("public_key_b64")] public string PublicKeyB64 { get; set; } = "";
    [JsonPropertyName("username")]       public string Username     { get; set; } = "";
    [JsonPropertyName("last_ip")]        public string LastIP       { get; set; } = "";
    // Optional base64-encoded JPEG/PNG used as the contact's avatar.
    [JsonPropertyName("photo_b64")]      public string? PhotoB64    { get; set; }
    // SHA256(relay_id) for this peer — persisted so the relay mailbox address
    // is known even when the peer hasn't been seen in the current session.
    [JsonPropertyName("relay_id_hash")]  public string? RelayIdHash { get; set; }
}

public sealed class PendingMessageConfig
{
    [JsonPropertyName("message_id")]         public string MessageId        { get; set; } = "";
    [JsonPropertyName("peer_public_key_b64")] public string PeerPublicKeyB64 { get; set; } = "";
    [JsonPropertyName("peer_username")]      public string PeerUsername     { get; set; } = "";
    [JsonPropertyName("text")]               public string Text             { get; set; } = "";
    [JsonPropertyName("timestamp")]          public double Timestamp        { get; set; }
    // True once the cloud relay Worker has confirmed (`{"ok":true}`) that this
    // message was stored. Drives the outbox retry loop in MessagingService:
    // entries still false get their store attempt retried on the relay poll
    // timer until this flips true or the entry is removed (delivered directly).
    // System.Text.Json tolerates the missing key in previously-queued JSON on
    // disk and defaults to false.
    [JsonPropertyName("relay_stored")]       public bool   RelayStored      { get; set; }
    // Which upload that was, and when: a relay copy lasts 72 hours, and only on
    // the relay it was sent to.
    [JsonPropertyName("relay_copy")]         public RelayCopy? RelayCopy    { get; set; }
    // The quote, when this is a reply. Without it a reply that had to wait
    // arrived as an ordinary message.
    [JsonPropertyName("reply_to_message_id")] public string? ReplyToMessageId { get; set; }
    [JsonPropertyName("reply_to_preview")]   public string? ReplyToPreview  { get; set; }
    [JsonPropertyName("reply_to_sender")]    public string? ReplyToSender   { get; set; }
}

/// <summary>The last upload of a queued message or change to the cloud relay.</summary>
public sealed class RelayCopy
{
    [JsonPropertyName("at")]      public double At      { get; set; }
    [JsonPropertyName("url")]     public string Url     { get; set; } = "";
    // The Worker said it remembers collected messages, so an expired copy may
    // be posted again without bringing back one the recipient has deleted.
    [JsonPropertyName("tracked")] public bool   Tracked { get; set; }
}

/// <summary>
/// An edit or a "delete for everyone" the peer has not been given yet. Kept
/// until a LAN write succeeds, like a queued message: both used to be tried once
/// and forgotten, leaving the peer with text its sender had withdrawn.
/// </summary>
public sealed class PendingControlConfig
{
    // The id its relay record is stored under. Fixed, so a retry replaces
    // nothing and duplicates nothing.
    [JsonPropertyName("record_id")]           public string RecordId         { get; set; } = "";
    [JsonPropertyName("peer_public_key_b64")] public string PeerPublicKeyB64 { get; set; } = "";
    [JsonPropertyName("op")]                  public string Op               { get; set; } = "";   // "edit" or "delete"
    [JsonPropertyName("target")]              public string Target           { get; set; } = "";   // message_id of the message it changes
    [JsonPropertyName("text")]                public string? Text            { get; set; }
    [JsonPropertyName("at")]                  public double At               { get; set; }
    [JsonPropertyName("relay_stored")]        public bool   RelayStored      { get; set; }
    [JsonPropertyName("relay_copy")]          public RelayCopy? RelayCopy    { get; set; }
}

// A file on its way to a peer. Stays here from the moment it is chosen until it
// has been sent or cannot be, whether or not the peer is online.
public sealed class PendingFileConfig
{
    [JsonPropertyName("file_path")]           public string FilePath        { get; set; } = "";
    [JsonPropertyName("peer_public_key_b64")] public string PeerPublicKeyB64 { get; set; } = "";
    [JsonPropertyName("peer_username")]       public string PeerUsername    { get; set; } = "";
    [JsonPropertyName("timestamp")]           public double Timestamp        { get; set; }
    // The transfer_id it will be sent under, which is also its bubble's
    // message_id. Missing in entries queued by 2.2.5 and earlier.
    [JsonPropertyName("transfer_id")]         public string? TransferId      { get; set; }
}

public sealed class AppConfig
{
    [JsonPropertyName("username")]              public string Username            { get; set; } = "User";
    [JsonPropertyName("contacts")]              public List<ContactConfig> Contacts { get; set; } = [];
    [JsonPropertyName("hidden_conversations")]  public List<string> HiddenConversations { get; set; } = [];
    [JsonPropertyName("archived_conversations")] public List<string> ArchivedConversations { get; set; } = [];
    [JsonPropertyName("pending_messages")]      public List<PendingMessageConfig> PendingMessages { get; set; } = [];
    [JsonPropertyName("pending_controls")]      public List<PendingControlConfig> PendingControls { get; set; } = [];
    [JsonPropertyName("pending_files")]         public List<PendingFileConfig> PendingFiles { get; set; } = [];
    [JsonPropertyName("update_server_url")]     public string UpdateServerURL    { get; set; } = "";
    [JsonPropertyName("inbox_dir")]             public string InboxDir           { get; set; } = "";
    [JsonPropertyName("update_repo")]           public string UpdateRepo         { get; set; } = "felzy613/lan-messenger";
    [JsonPropertyName("last_update_check")]     public double LastUpdateCheck    { get; set; }
    [JsonPropertyName("start_in_tray")]         public bool   StartInTray        { get; set; } = false;
    [JsonPropertyName("close_to_tray")]         public bool   CloseToTray        { get; set; } = true;
    // When true, undeliverable messages are posted to RelayWorkerUrl so the
    // recipient can pick them up when they come back online.
    [JsonPropertyName("relay_enabled")]         public bool   RelayEnabled       { get; set; } = false;
    // URL of a Cloudflare Worker (or compatible endpoint) that stores offline
    // messages. Empty by default — users supply their own Worker URL.
    [JsonPropertyName("relay_worker_url")]      public string RelayWorkerUrl     { get; set; } = "";
    // User-chosen folder for screenshots. Empty means default (Downloads\LAN Messenger Screenshots).
    [JsonPropertyName("screenshot_dir")]        public string ScreenshotDir      { get; set; } = "";
    // Remote desktop, off by default and deliberately one switch for the whole
    // feature in both directions. Stored as a string so a later mode is a new
    // case rather than a config migration, and so an unrecognised value can fail
    // closed — see RemoteDesktopModeParser.Parse. Serialized through the raw
    // string for exactly that reason: System.Text.Json would throw on a value
    // this build does not know, taking the rest of the config with it.
    [JsonPropertyName("remote_desktop_mode")]   public string RemoteDesktopModeRaw { get; set; } =
        RemoteDesktopModeParser.OffToken;
    // Set while the offer to take over the Python app's identity and history is
    // waiting for an answer, so quitting with the question open does not lose
    // it. Only written when true; older versions ignore it.
    [JsonPropertyName("python_import_pending")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PythonImportPending { get; set; }

    [JsonIgnore]
    public RemoteDesktopMode RemoteDesktopMode
    {
        get => RemoteDesktopModeParser.Parse(RemoteDesktopModeRaw);
        set => RemoteDesktopModeRaw = value.ToToken();
    }

    /// <summary>
    /// Decodes a config file, leaving out only what cannot be read. One bad
    /// contact or queued message used to fail the decode, and with it went every
    /// contact and the whole outbox. Throws when the file is not a JSON object.
    /// </summary>
    public static SafeFile.Decoded<AppConfig> Decode(byte[] data)
    {
        var json = SafeFile.Text(data);
        try { return new(Parse(json), Complete: true); }
        catch (JsonException) { }

        if (JsonNode.Parse(json) is not JsonObject fields) throw new JsonException("not a JSON object");
        foreach (var (key, value) in fields.ToList())
        {
            if (Reads(key, value)) continue;
            LanLogger.Warn("Storage", $"config.json: part of \"{key}\" could not be read");
            if (value is JsonArray list)
                fields[key] = new JsonArray(list.Where(item => Reads(key, new JsonArray(item?.DeepClone())))
                                                .Select(item => item?.DeepClone()).ToArray());
            else
                fields.Remove(key);
        }
        return new(Parse(fields.ToJsonString()), Complete: false);

        static bool Reads(string key, JsonNode? value)
        {
            try { Parse(new JsonObject { [key] = value?.DeepClone() }.ToJsonString()); return true; }
            catch (JsonException) { return false; }
        }
    }

    private static AppConfig Parse(string json)
    {
        var config = JsonSerializer.Deserialize<AppConfig>(json) ?? throw new JsonException("not a JSON object");
        // An explicit null is not an error to the serializer, only to whatever
        // reads the list later.
        config.Contacts              = Present(config.Contacts);
        config.HiddenConversations   = Present(config.HiddenConversations);
        config.ArchivedConversations = Present(config.ArchivedConversations);
        config.PendingMessages       = Present(config.PendingMessages);
        config.PendingControls       = Present(config.PendingControls);
        config.PendingFiles          = Present(config.PendingFiles);
        return config;

        static List<T> Present<T>(List<T>? list) => list?.Where(item => item is not null).ToList() ?? [];
    }
}

// Manages reading/writing config.json in %APPDATA%\LanMessenger\.
// The private key is NOT stored here — it lives in a DPAPI-protected file (KeyManager).
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions _saveOpts = new() { WriteIndented = true };

    public static ConfigStore Shared { get; } = new(
        AppDataFolder.Location,
        TestIsolation.IsActive
            ? TestIsolation.ScratchPath("python")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lan_messenger"));

    private readonly string _appDataDir;
    private readonly SafeFile _file;
    // Python app's config path for migration detection
    private readonly string _pythonConfigPath;

    public AppConfig Config { get; private set; } = new();

    /// <summary>
    /// Why config.json could not be opened, or null. While it is set nothing is
    /// saved, because what is in memory is not what the user had.
    /// </summary>
    public string? LoadFailure { get; private set; }

    /// <summary>
    /// There was no config when this launch began. Asked once, at load: the
    /// first save creates the file, so looking later always says "no".
    /// </summary>
    public bool IsFirstRun { get; private set; }

    public ConfigStore(string directory, string pythonDirectory, int[]? retryDelays = null)
    {
        _appDataDir = directory;
        _file = new SafeFile(Path.Combine(directory, "config.json"), retryDelays);
        _pythonConfigPath = Path.Combine(pythonDirectory, "config.json");
        try { Directory.CreateDirectory(directory); }
        catch (Exception ex) { LanLogger.Error("Storage", $"could not create {directory}: {ex.Message}"); }
        Load();
    }

    // MARK: - Default paths

    public string InboxDirectory =>
        string.IsNullOrEmpty(Config.InboxDir)
            ? Path.Combine(_appDataDir, "Received")
            : Config.InboxDir;

    public string ConfigFilePath => _file.FilePath;

    public string HistoryFilePath => Path.Combine(_appDataDir, "history.enc");

    // The logger owns this path, as on macOS, so nothing that resolves the logs
    // directory through ConfigStore can land somewhere the logger's own guard
    // does not cover.
    public string LogsDirectory => LanLogger.LogsDirectory;

    public string UpdateStagingDirectory => Path.Combine(_appDataDir, "Updates");

    public string AppDataDirectory => _appDataDir;

    public string ScreenshotDirectory =>
        string.IsNullOrEmpty(Config.ScreenshotDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "LAN Messenger Screenshots")
            : Config.ScreenshotDir;

    // MARK: - Persistence

    /// <summary>Safe to call again after a failure.</summary>
    public void Load()
    {
        LoadFailure = null;
        IsFirstRun = false;
        var outcome = _file.Load(AppConfig.Decode);
        if (outcome.Value is not null) Config = outcome.Value;
        switch (outcome.Result)
        {
            case SafeFile.Result.Missing:
                IsFirstRun = true;
                break;
            case SafeFile.Result.Partial:
                Save();
                StartupNotices.Add("Some of your settings, contacts or unsent messages could not be read and were left out. " +
                    $"The original file was kept as {outcome.Kept}.");
                break;
            case SafeFile.Result.Restored:
                StartupNotices.Add("Your settings and contacts file was missing or damaged, so the last good copy was restored. " +
                    "The most recent change may be missing." +
                    (outcome.Kept is null ? "" : $" The damaged file was kept as {outcome.Kept}."));
                break;
            case SafeFile.Result.Lost:
                StartupNotices.Add("Your settings and contacts file is damaged and had no usable backup, so LAN Messenger " +
                    $"started with empty settings. The damaged file was kept as {outcome.Kept}.");
                break;
            case SafeFile.Result.Blocked:
                LoadFailure = outcome.Reason ?? "unknown error";
                break;
        }
    }

    // Called from both the UI thread and background tasks (update checks,
    // pending-queue completions). The lock spans the snapshot and the write, so
    // an older snapshot can never land on top of a newer one.
    private readonly object _saveLock = new();

    public void Save()
    {
        if (LoadFailure is not null)
        {
            LanLogger.Error("Storage", "config.json not saved: it was never loaded");
            return;
        }
        try
        {
            lock (_saveLock) _file.Write(JsonSerializer.SerializeToUtf8Bytes(Config, _saveOpts));
        }
        catch (Exception ex)
        {
            // Not only a full disk: a list changed by the UI thread while a
            // background save walks it lands here too, and the change that
            // caused it brings its own save.
            LanLogger.Error("Storage", $"config.json could not be saved: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // MARK: - Migration from Python app

    /// <summary>A Python config exists and no native config existed when this launch began.</summary>
    public bool NeedsMigration => IsFirstRun && File.Exists(_pythonConfigPath);

    public string PythonHistoryPath => Path.Combine(Path.GetDirectoryName(_pythonConfigPath)!, "history.enc");

    /// <summary>The Python app's raw private key in base64, or null when it has none.</summary>
    public string? PythonPrivateKey()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_pythonConfigPath));
            return Text(doc.RootElement, "private_key_b64");
        }
        catch (Exception ex)
        {
            LanLogger.Error("Migration", $"the Python app's config could not be read: {ex.Message}");
            return null;
        }
    }

    // Import everything except the private key and history from the Python
    // config. Those two belong together, one opens the other, and the user is
    // asked about them: PythonImportPending holds the question open.
    public void ImportPythonConfig()
    {
        IsFirstRun = false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_pythonConfigPath));
            var root = doc.RootElement;

            Config.Username        = Text(root, "username") ?? Config.Username;
            Config.UpdateServerURL = Text(root, "update_server_url") ?? "";
            Config.InboxDir        = Text(root, "inbox_dir") ?? "";

            if (root.TryGetProperty("hidden_conversations", out var hc) && hc.ValueKind == JsonValueKind.Array)
                Config.HiddenConversations = hc.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!).Where(s => s.Length > 0).ToList();

            // Field by field: GetString throws on a missing or non-text one,
            // which cost every contact when a single one had it.
            if (root.TryGetProperty("contacts", out var contacts) && contacts.ValueKind == JsonValueKind.Array)
                Config.Contacts = contacts.EnumerateArray().Select(c => new ContactConfig
                {
                    PublicKeyB64 = Text(c, "public_key_b64") ?? "",
                    Username     = Text(c, "username") ?? "",
                    LastIP       = Text(c, "last_ip") ?? "",
                }).Where(c => c.PublicKeyB64.Length > 0).ToList();

            Config.PythonImportPending = Text(root, "private_key_b64") is not null;
            Save();
        }
        catch (Exception ex)
        {
            LanLogger.Error("Migration", $"the Python app's config could not be read: {ex.Message}");
            StartupNotices.Add("Settings from the older LAN Messenger app were found but could not be read, " +
                $"so nothing was imported. They are still at {_pythonConfigPath}.");
        }
    }

    /// <summary>The question about the Python app's identity has been answered.</summary>
    public void FinishPythonImport()
    {
        Config.PythonImportPending = false;
        Save();
    }

    private static string? Text(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
