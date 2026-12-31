using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Services;
using System.Text.Json;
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

// File queued for an offline peer; delivered when the peer reappears.
public sealed class PendingFileConfig
{
    [JsonPropertyName("file_path")]           public string FilePath        { get; set; } = "";
    [JsonPropertyName("peer_public_key_b64")] public string PeerPublicKeyB64 { get; set; } = "";
    [JsonPropertyName("peer_username")]       public string PeerUsername    { get; set; } = "";
    [JsonPropertyName("timestamp")]           public double Timestamp        { get; set; }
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

    [JsonIgnore]
    public RemoteDesktopMode RemoteDesktopMode
    {
        get => RemoteDesktopModeParser.Parse(RemoteDesktopModeRaw);
        set => RemoteDesktopModeRaw = value.ToToken();
    }
}

// Manages reading/writing config.json in %APPDATA%\LanMessenger\.
// The private key is NOT stored here — it lives in a DPAPI-protected file (KeyManager).
public sealed class ConfigStore
{
    private static readonly string _appDataDir = ResolveAppDataDir();

    private static string ResolveAppDataDir()
    {
        // No test saves config today, but every queued message or contact
        // change does, and a test that reached one would put its pending
        // message in the real outbox. See TestIsolation.
        if (TestIsolation.IsActive) return TestIsolation.ScratchPath("config");

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(appData))
            appData = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrEmpty(appData))
            appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "Roaming");
        return Path.Combine(appData, "LanMessenger");
    }

    public static ConfigStore Shared { get; } = new();

    private readonly string _configPath;
    // Python app's config path for migration detection
    private readonly string _pythonConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".lan_messenger", "config.json");

    public AppConfig Config { get; private set; } = new();

    private ConfigStore()
    {
        Directory.CreateDirectory(_appDataDir);
        _configPath = Path.Combine(_appDataDir, "config.json");
        Load();
    }

    // MARK: - Default paths

    public string InboxDirectory =>
        string.IsNullOrEmpty(Config.InboxDir)
            ? Path.Combine(_appDataDir, "Received")
            : Config.InboxDir;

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

    public void Load()
    {
        if (!File.Exists(_configPath)) return;
        try
        {
            var json = File.ReadAllText(_configPath);
            Config = JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
        }
        catch { Config = new AppConfig(); }
    }

    private static readonly JsonSerializerOptions _saveOpts = new() { WriteIndented = true };
    private readonly object _saveLock = new();

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Config, _saveOpts);
            // Serialize writers and replace atomically: Save() is called from
            // both the UI thread and background tasks (update checks, pending-
            // queue completions). Interleaved direct writes could corrupt
            // config.json, and a corrupt config silently drops all contacts on
            // the next launch.
            lock (_saveLock)
            {
                var tmp = _configPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _configPath, overwrite: true);
            }
        }
        catch { }
    }

    // MARK: - Migration from Python app

    public bool NeedsMigration =>
        !File.Exists(_configPath) && File.Exists(_pythonConfigPath);

    // Import non-key fields from the Python config.json.
    // Returns the raw private key base64 string if present (caller decides what to do with it).
    public string? ImportPythonConfig()
    {
        if (!File.Exists(_pythonConfigPath)) return null;
        try
        {
            var json = File.ReadAllText(_pythonConfigPath);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("username", out var u)) Config.Username = u.GetString() ?? Config.Username;
            if (root.TryGetProperty("update_server_url", out var url)) Config.UpdateServerURL = url.GetString() ?? "";
            if (root.TryGetProperty("inbox_dir", out var inbox)) Config.InboxDir = inbox.GetString() ?? "";

            if (root.TryGetProperty("hidden_conversations", out var hc) && hc.ValueKind == JsonValueKind.Array)
                Config.HiddenConversations = hc.EnumerateArray()
                    .Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();

            if (root.TryGetProperty("contacts", out var contacts) && contacts.ValueKind == JsonValueKind.Array)
                Config.Contacts = contacts.EnumerateArray().Select(c =>
                {
                    c.TryGetProperty("public_key_b64", out var k);
                    c.TryGetProperty("username", out var n);
                    c.TryGetProperty("last_ip", out var ip);
                    return new ContactConfig
                    {
                        PublicKeyB64 = k.GetString() ?? "",
                        Username     = n.GetString() ?? "",
                        LastIP       = ip.GetString() ?? "",
                    };
                }).Where(c => c.PublicKeyB64.Length > 0).ToList();

            Save();

            // Copy history.enc if present
            var pyHistory = Path.Combine(Path.GetDirectoryName(_pythonConfigPath)!, "history.enc");
            if (File.Exists(pyHistory) && !File.Exists(HistoryFilePath))
                File.Copy(pyHistory, HistoryFilePath);

            // Return raw private key b64 if present
            if (root.TryGetProperty("private_key_b64", out var key))
                return key.GetString();

            return null;
        }
        catch { return null; }
    }
}
