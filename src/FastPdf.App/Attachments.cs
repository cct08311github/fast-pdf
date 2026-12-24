using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>
/// Copies of documents that had no file of their own, such as attachments dragged out of an e-mail. They last until
/// the program ends. Annotations on them must be saved as a new file, or they would be lost.
/// </summary>
internal static class Attachments
{
    private const int LongestName = 100;

    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastPdf", "attachments");
    private static readonly string Session = Path.Combine(Root, Guid.NewGuid().ToString("N"));
    private const string InUse = "in-use";
    private static int _count;

    /// <summary>Open as long as the program runs, so that a second copy of the program leaves the folder alone.</summary>
    private static FileStream? _inUse;

    /// <summary>True for the copies made here, and for those that Outlook makes when an attachment is double-clicked.</summary>
    public static bool IsCopy(string path) =>
        path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        path.Contains(@"\Content.Outlook\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Creates the file for a copy. The name comes from outside, so only its harmless part is used.</summary>
    public static FileStream Create(string name)
    {
        var folder = Path.Combine(Session, (++_count).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        _inUse ??= new FileStream(Path.Combine(Session, InUse), FileMode.Create, FileAccess.Write, FileShare.None);
        return new FileStream(Path.Combine(folder, SafeName(name)), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    private static string SafeName(string name)
    {
        var last = name[(name.LastIndexOfAny(['\\', '/']) + 1)..];
        var stem = Path.GetFileNameWithoutExtension(last);
        stem = string.Concat(stem.Select(c => c < ' ' || "<>:\"|?*".Contains(c) ? '_' : c)).Trim(' ', '.');
        if (stem.Length > LongestName) stem = stem[..LongestName].TrimEnd(' ', '.');
        // Windows keeps a few names, such as CON and COM1, for devices.
        return stem.Length == 0 ? "附件.pdf" : IsDevice(stem.Split('.')[0].TrimEnd()) ? $"_{stem}.pdf" : $"{stem}.pdf";
    }

    private static bool IsDevice(string name) => name.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or ['C', 'O', 'M', _] or ['L', 'P', 'T', _];

    /// <summary>Removes what an earlier run left behind.</summary>
    public static void RemoveOld()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var folder in Directory.GetDirectories(Root))
                if (!PageTools.SamePath(folder, Session) && !IsInUse(folder)) Remove(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Timing.Log($"old attachments: {e.GetType().Name}"); }
    }

    private static bool IsInUse(string folder)
    {
        var path = Path.Combine(folder, InUse);
        if (!File.Exists(path)) return false;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public static void RemoveMine()
    {
        _inUse?.Dispose();
        _inUse = null;
        Remove(Session);
    }

    private static void Remove(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Timing.Log($"attachments not removed: {e.GetType().Name}"); }
    }
}
