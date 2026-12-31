namespace LanMessenger.Core.Persistence;

/// <summary>
/// Turns the name a file was sent under into one Windows can save.
///
/// A Mac allows almost any character in a name, so <c>What next?.pdf</c> or
/// <c>10:30 notes.txt</c> is ordinary there and cannot be created here. Worse
/// than failing, <c>notes.txt:draft</c> is accepted by NTFS and written to a
/// hidden stream of <c>notes.txt</c>. The macOS side does not do this: there a
/// backslash or a question mark is just a character.
/// </summary>
public static class WindowsFileName
{
    /// <summary>
    /// NTFS allows 255 characters. While it arrives, a file is named
    /// <c>{32-character id}_{name}.part</c>, which leaves this many.
    /// </summary>
    public const int MaxLength = 217;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    public static string Make(string name)
    {
        var safe = string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c));

        if (safe.Length > MaxLength)
        {
            // The extension is what decides which program opens it. One this
            // long is not an extension.
            var ext = Path.GetExtension(safe);
            if (ext.Length > 20) ext = "";
            var stem = safe[..(MaxLength - ext.Length)];
            if (char.IsHighSurrogate(stem[^1])) stem = stem[..^1];
            safe = stem + ext;
        }

        // Windows drops these silently, so the file would not be where its
        // bubble says it is.
        safe = safe.TrimEnd('.', ' ');

        // Reserved with any extension: NUL.txt is still the null device.
        if (Reserved.Contains(safe.Split('.')[0].TrimEnd(' '))) safe = "_" + safe;
        return safe.Length == 0 ? "file" : safe;
    }
}
