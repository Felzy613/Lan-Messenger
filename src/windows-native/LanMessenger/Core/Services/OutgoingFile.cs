using LanMessenger.Core.Persistence;

namespace LanMessenger.Core.Services;

/// <summary>Opens a file for sending, or says why it cannot be sent.</summary>
public static class OutgoingFile
{
    /// <summary>
    /// The largest size <c>file_start</c> may announce. A receiver drops a
    /// larger one without a word, so it has to be refused here.
    /// </summary>
    public const long MaxSize = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// The file cannot be sent, now or on a retry. The message is what its
    /// bubble says.
    /// </summary>
    public sealed class UnsendableException(string reason) : Exception(reason);

    /// <summary>
    /// Why <paramref name="path"/> can never be sent, or null. Asked when a file
    /// is chosen, so a folder says so at once even if the peer is offline. Does
    /// not open the file: that can wait on a slow disk, and this runs on the UI
    /// thread.
    /// </summary>
    public static string? Problem(string path)
    {
        try
        {
            if (Directory.Exists(path)) return FileFailure.Folder;
            var info = new FileInfo(path);
            if (!info.Exists) return FileFailure.Missing;
            return info.Length > MaxSize ? FileFailure.TooLarge : null;
        }
        catch (Exception) { return FileFailure.Unreadable; }
    }

    /// <summary>
    /// The size to announce is the length of the stream this returns, not that
    /// of a second look at the path.
    /// </summary>
    /// <exception cref="UnsendableException"/>
    public static FileStream Open(string path)
    {
        FileStream stream;
        try
        {
            // File.OpenRead shares a file only with other readers, and so fails
            // on anything that is open for editing. Word and Excel allow others
            // to read a document they have open, as long as we allow them to
            // write to it in turn.
            stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex)
        {
            throw new UnsendableException(ex switch
            {
                _ when Directory.Exists(path)                               => FileFailure.Folder,
                FileNotFoundException or DirectoryNotFoundException         => FileFailure.Missing,
                // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
                IOException io when (io.HResult & 0xFFFF) is 32 or 33       => FileFailure.InUse,
                _                                                           => FileFailure.Unreadable,
            });
        }
        if (stream.Length <= MaxSize) return stream;
        stream.Dispose();
        throw new UnsendableException(FileFailure.TooLarge);
    }
}
