using LanMessenger.Core.Protocol;
using LanMessenger.Core.Services;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace LanMessenger.Core.Persistence;

public sealed record TransferKey(string IP, string TransferId);

public sealed class IncomingTransfer
{
    public string TransferId        { get; init; } = "";
    public string Filename          { get; init; } = "";
    public long   TotalSize         { get; init; }
    public string SenderIP          { get; init; } = "";
    public string SenderPublicKeyB64 { get; init; } = "";
    public string TempFilePath      { get; init; } = "";
    public long   BytesReceived     { get; set; }
    public FileStream? TempStream   { get; set; }
    /// The first failure ends a transfer; whatever else was already on its way
    /// is dropped. Only touched by the transfer's own channel consumer.
    public bool   Failed            { get; set; }
}

// Tracks in-flight incoming and outgoing file transfers (same model as Swift).
public sealed class FileTransferStore
{
    public static FileTransferStore Shared { get; } = new();

    // Keyed by the connection a file arrives on; which conversation it belongs
    // to is SenderPublicKeyB64. Concurrent because transfers are added on the UI
    // thread and removed by whichever thread writes that file.
    public ConcurrentDictionary<TransferKey, IncomingTransfer> Incoming { get; } = new();
    public HashSet<string> ActiveOutgoing { get; } = [];   // peer keys with an active transfer

    private FileTransferStore() { }

    public IncomingTransfer? BeginIncoming(
        string transferId, string filename, long size,
        string senderIP, string senderPublicKeyB64, string inboxDir)
    {
        var safe = WindowsFileName.Make(PacketValidator.SanitizeFilename(filename));
        try
        {
            Directory.CreateDirectory(inboxDir);
            var tempPath = Path.Combine(inboxDir, $"{transferId}_{safe}.part");
            // Both halves came from the peer: a separator in either would create
            // or empty a file outside the inbox.
            if (!IsDirectlyIn(inboxDir, tempPath)) return null;
            var stream = File.Create(tempPath);
            var transfer = new IncomingTransfer
            {
                TransferId         = transferId,
                Filename           = safe,
                TotalSize          = size,
                SenderIP           = senderIP,
                SenderPublicKeyB64 = senderPublicKeyB64,
                TempFilePath       = tempPath,
                TempStream         = stream,
            };
            var key = new TransferKey(senderIP, transferId);
            Incoming[key] = transfer;
            return transfer;
        }
        catch { return null; }
    }

    private static bool IsDirectlyIn(string dir, string path) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),
                      Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)),
                      StringComparison.OrdinalIgnoreCase);

    public void AppendChunk(byte[] data, TransferKey key)
    {
        if (!Incoming.TryGetValue(key, out var t) || t.TempStream is null) return;
        t.TempStream.Write(data);
        t.BytesReceived += data.Length;
    }

    // Closes the temp file and renames it to its final name. Returns where the
    // file now is: under its temp name if it could not be renamed, so a file
    // that arrived is never lost. Null when the last of it could not be written
    // or it has disappeared, with nothing left behind.
    public string? FinalizeIncoming(TransferKey key, string inboxDir)
    {
        if (!Incoming.TryRemove(key, out var t)) return null;
        try
        {
            // Writes out what is still buffered, which is where a full disk can
            // first show.
            t.TempStream?.Dispose();
        }
        catch (Exception ex)
        {
            LanLogger.Error("FileTransfer", $"closing \"{Path.GetFileName(t.TempFilePath)}\" failed: {ex.Message}");
            try { File.Delete(t.TempFilePath); } catch { }
            return null;
        }
        t.TempStream = null;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var finalPath = FindAvailablePath(Path.Combine(inboxDir, t.Filename));
                File.Move(t.TempFilePath, finalPath, overwrite: false);
                return finalPath;
            }
            catch (Exception ex)
            {
                // A virus scanner opens a new file the moment it is closed, and
                // for as long as that takes it cannot be renamed.
                if (attempt < 10 && File.Exists(t.TempFilePath))
                {
                    Thread.Sleep(100);
                    continue;
                }
                LanLogger.Error("FileTransfer",
                    $"could not rename \"{Path.GetFileName(t.TempFilePath)}\": {ex.GetType().Name}: {ex.Message}");
                return File.Exists(t.TempFilePath) ? t.TempFilePath : null;
            }
        }
    }

    // Abandons a transfer: closes and deletes its temp file.
    public void CancelIncoming(TransferKey key)
    {
        if (!Incoming.TryRemove(key, out var t)) return;
        // On a full disk, closing fails too.
        try { t.TempStream?.Dispose(); } catch { }
        t.TempStream = null;
        try { File.Delete(t.TempFilePath); } catch { }
    }

    // MARK: - Leftovers

    // The names this app gives a file it is still receiving.
    private static readonly Regex PartName = new(@"\A[0-9a-f]{32}_.+\.part\z", RegexOptions.Singleline);

    /// <summary>
    /// What interrupted transfers may have left in the inbox. Off the UI thread:
    /// the inbox can be a slow network folder. It can also be any folder the
    /// user picked, Downloads included, so only files with our own temp name,
    /// directly inside it, are listed.
    /// </summary>
    public static List<string> UnfinishedFiles(string inboxDir)
    {
        try
        {
            return Directory.EnumerateFiles(inboxDir)
                .Where(path => PartName.IsMatch(Path.GetFileName(path))).ToList();
        }
        catch { return []; }   // no inbox yet
    }

    /// <summary>
    /// Deletes those files, except any that is arriving right now and any named
    /// in <paramref name="keeping"/>: when the final rename fails, the temp file
    /// <i>is</i> the received file, and history points at it.
    /// </summary>
    public void RemoveUnfinished(IEnumerable<string> files, IReadOnlySet<string> keeping)
    {
        var arriving = Incoming.Values.Select(t => Path.GetFileName(t.TempFilePath)).ToHashSet();
        var removed = 0;
        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            if (arriving.Contains(name) || keeping.Contains(name)) continue;
            try { File.Delete(path); removed++; } catch { }
        }
        if (removed > 0) LanLogger.Info("FileTransfer", $"removed {removed} unfinished file(s) from the inbox");
    }

    private static string FindAvailablePath(string basePath)
    {
        if (!File.Exists(basePath)) return basePath;
        var stem = Path.GetFileNameWithoutExtension(basePath);
        var ext  = Path.GetExtension(basePath);
        var dir  = Path.GetDirectoryName(basePath)!;
        for (int i = 1; i <= 999; i++)
        {
            var candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Convert.ToHexString(Guid.NewGuid().ToByteArray())[..8]}{ext}");
    }

    // MARK: - Outgoing
    //
    // The queue is pending_files in the config, and nothing else. It used to be
    // moved into memory when the peer appeared, so quitting before a file had
    // gone out lost it without a word. Keyed by the peer's identity key, never
    // by address: a file waits for that device, and the address it is sent to is
    // looked up when it is sent. UI thread only.

    private static List<PendingFileConfig> Pending => ConfigStore.Shared.Config.PendingFiles;

    public static string NewTransferId() => Guid.NewGuid().ToString("N");

    public void Enqueue(PendingFileConfig item)
    {
        Pending.Add(item);
        ConfigStore.Shared.Save();
    }

    public PendingFileConfig? NextOutgoing(string peer) =>
        Pending.Find(f => f.PeerPublicKeyB64 == peer && f.TransferId is not null);

    public bool RemoveOutgoing(string id)
    {
        if (Pending.RemoveAll(f => f.TransferId == id) == 0) return false;
        ConfigStore.Shared.Save();
        return true;
    }

    public void RenameOutgoing(string oldId, string newId)
    {
        if (Pending.Find(f => f.TransferId == oldId) is not { } item) return;
        item.TransferId = newId;
        ConfigStore.Shared.Save();
    }

    /// <summary>Lets the peer's other files go first.</summary>
    public void MoveOutgoingToBack(string id)
    {
        if (Pending.Find(f => f.TransferId == id) is not { } item) return;
        Pending.Remove(item);
        Pending.Add(item);
        ConfigStore.Shared.Save();
    }

    public void MarkTransferStarted(string peer) => ActiveOutgoing.Add(peer);

    public void MarkTransferFinished(string peer) => ActiveOutgoing.Remove(peer);
}
