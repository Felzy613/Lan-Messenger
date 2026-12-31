using LanMessenger.Core.Services;
using System.Globalization;

namespace LanMessenger.Core.Persistence;

/// <summary>
/// Reads and writes a file the user cannot get back: <c>config.json</c>
/// (contacts, queues) and <c>history.enc</c>.
///
/// Both used to be loaded inside a bare <c>catch</c>, which made "there is no
/// file", "the file could not be opened just now" and "the file is damaged" the
/// same thing: start empty, and let the next save write that emptiness over the
/// original. The three are different outcomes here, and only the first one
/// means a new user.
///
/// Next to the file itself this keeps <c>&lt;name&gt;.bak</c>, a copy of the
/// last good save, and at most <see cref="MaxKept"/> copies named
/// <c>&lt;name&gt;.unreadable-&lt;date&gt;</c> of files that could not be read.
/// Older versions of the app ignore both. Mirrors <c>SafeFile.swift</c>.
/// </summary>
public sealed class SafeFile
{
    public enum Result
    {
        /// <summary>Nothing on disk and no backup: a first run.</summary>
        Missing,
        Loaded,
        /// <summary>Loaded except for some entries. The untouched original is in Kept.</summary>
        Partial,
        /// <summary>The file was damaged or gone and its backup was used instead.</summary>
        Restored,
        /// <summary>Damaged, with no backup that can be read. The original is in Kept.</summary>
        Lost,
        /// <summary>
        /// It exists but could not be opened. Nothing was changed, and nothing
        /// may be saved over it.
        /// </summary>
        Blocked,
    }

    public sealed record Outcome<T>(Result Result, T? Value = default, string? Kept = null, string? Reason = null);

    /// <summary>Complete is false when part of the file had to be left out.</summary>
    public readonly record struct Decoded<T>(T Value, bool Complete);

    public const int MaxKept = 5;

    // Waits between attempts to open a file that exists. A virus scanner or a
    // sync client is gone within a second or two.
    private static readonly int[] DefaultRetryDelays = [100, 400, 1000];

    private readonly int[] _retryDelays;
    private readonly object _writeLock = new();

    public string FilePath { get; }
    public string BackupPath => FilePath + ".bak";
    private string Name => Path.GetFileName(FilePath);

    public SafeFile(string path, int[]? retryDelays = null)
    {
        FilePath = path;
        _retryDelays = retryDelays ?? DefaultRetryDelays;
    }

    // MARK: - Load

    public Outcome<T> Load<T>(Func<byte[], Decoded<T>> decode)
    {
        if (!TryRead(FilePath, _retryDelays, out var data, out var reason))
            return new(Result.Blocked, Reason: reason);

        if (data is not null && Attempt(decode, data, FilePath) is { } main)
        {
            if (main.Complete)
            {
                // Also covers the first launch after an update, and one after
                // an older version saved without touching the backup.
                if (!TryRead(BackupPath, [], out var old, out _) || old is null || !old.AsSpan().SequenceEqual(data))
                    TryReplace(BackupPath, data);
                return new(Result.Loaded, main.Value);
            }
            return Keep(FilePath, moving: false) is { } copy
                ? new(Result.Partial, main.Value, copy)
                : new(Result.Blocked, Reason: "Part of it is damaged and a copy could not be made.");
        }

        if (!TryRead(BackupPath, _retryDelays, out var backup, out reason))
            return new(Result.Blocked, Reason: reason);
        if (data is null && backup is null) return new(Result.Missing);

        string? kept = null;
        if (data is not null && (kept = Keep(FilePath, moving: true)) is null)
            return new(Result.Blocked, Reason: "It is damaged and could not be moved aside.");

        if (backup is not null)
        {
            if (Attempt(decode, backup, BackupPath) is { } restored)
            {
                Write(backup);
                Log($"{Name} was {(data is null ? "gone" : "damaged")}; restored from its backup");
                return new(Result.Restored, restored.Value, kept);
            }
            var keptBackup = Keep(BackupPath, moving: true);
            if (kept is null && keptBackup is null)
                return new(Result.Blocked, Reason: "Its backup is damaged and could not be moved aside.");
            kept ??= keptBackup;
        }
        return new(Result.Lost, Kept: kept);
    }

    /// <summary>
    /// False when something is at <paramref name="path"/> that could not be
    /// read; true with null data when nothing is there.
    /// </summary>
    public static bool TryRead(string path, int[]? retryDelays, out byte[]? data, out string? reason)
    {
        data = null;
        reason = null;
        foreach (var delay in new[] { 0 }.Concat(retryDelays ?? DefaultRetryDelays))
        {
            if (delay > 0) Thread.Sleep(delay);
            try
            {
                data = File.ReadAllBytes(path);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // GetAttributes answers for a link itself, so a link to a disk
                // that is not there is told apart from no file at all.
                try { File.GetAttributes(path); }
                catch (Exception gone) when (gone is FileNotFoundException or DirectoryNotFoundException) { return true; }
                catch { }
                reason = "It is a link to something that is not there.";
            }
            catch (Exception ex) { reason = ex.Message; }
        }
        Log($"{Path.GetFileName(path)} exists but could not be read: {reason}");
        return false;
    }

    /// <summary>The text of a file, whatever encoding its byte order mark names.</summary>
    public static string Text(byte[] data)
    {
        using var reader = new StreamReader(new MemoryStream(data));
        return reader.ReadToEnd();
    }

    private static Decoded<T>? Attempt<T>(Func<byte[], Decoded<T>> decode, byte[] data, string source)
    {
        try { return decode(data); }
        catch (Exception ex)
        {
            Log($"{Path.GetFileName(source)} ({data.Length} bytes) could not be decoded: {ex.Message}");
            return null;
        }
    }

    // MARK: - Save

    /// <summary>
    /// Replaces the file, then its backup with the same bytes. Each is written
    /// beside its target and moved over it, so a crash or a full disk leaves the
    /// previous version. False, and a log line, when the file itself could not
    /// be replaced.
    /// </summary>
    public bool Write(byte[] data)
    {
        lock (_writeLock)
        {
            if (!TryReplace(FilePath, data)) return false;
            TryReplace(BackupPath, data);
            return true;
        }
    }

    private static bool TryReplace(string target, byte[] data)
    {
        try { WriteAtomically(target, data, overwrite: true); return true; }
        catch (Exception ex)
        {
            LanLogger.Error("Storage", $"could not write {Path.GetFileName(target)}: {ex.Message}");
            return false;
        }
    }

    public static void WriteAtomically(string target, byte[] data, bool overwrite)
    {
        // Moving over a link would replace the link, not the file.
        try { target = File.ResolveLinkTarget(target, returnFinalTarget: true)?.FullName ?? target; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // no file there yet
        var temp = target + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                // The contents have to reach the disk before the new name does,
                // or a power cut can leave that name on an empty file.
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 1; ; attempt++)
            {
                try { File.Move(temp, target, overwrite); return; }
                // A scanner or an indexer has the old file open for a moment.
                catch (Exception ex) when (attempt < 4 && (overwrite || !File.Exists(target))
                                           && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(25 * attempt);
                }
            }
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }

    // MARK: - Copies of unreadable files

    private static string? Keep(string source, bool moving)
    {
        var prefix = Path.GetFileName(source) + ".unreadable-";
        var folder = Path.GetDirectoryName(source)!;
        var stem = Path.Combine(folder,
            prefix + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var target = stem;
        for (var n = 2; n < 100 && File.Exists(target); n++) target = $"{stem}-{n}";
        try
        {
            if (moving) File.Move(source, target);
            else File.Copy(source, target);
        }
        catch (Exception ex)
        {
            Log($"could not keep {Path.GetFileName(source)} as {Path.GetFileName(target)}: {ex.Message}");
            return null;
        }
        Log($"kept the original as {Path.GetFileName(target)}");

        // The oldest copy is the likeliest to hold what the user is missing, so
        // it stays, and so does the one just made; those in between go first.
        try
        {
            var others = Directory.GetFiles(folder, prefix + "*").Where(f => f != target)
                .OrderBy(f => f, StringComparer.Ordinal).ToList();
            while (others.Count >= MaxKept)
            {
                File.Delete(others[1]);
                others.RemoveAt(1);
            }
        }
        catch (Exception ex) { Log($"could not remove an old copy: {ex.Message}"); }
        return target;
    }

    private static void Log(string message) => LanLogger.Warn("Storage", message);
}
