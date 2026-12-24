using System.Globalization;

namespace FastPdf.Engine;

/// <summary>A PDF as the folder shows it.</summary>
public readonly record struct FoundFile(string Name, DateTime Changed, long Size);

/// <summary>A PDF in the watched folder, and what the user did with it. Times are UTC.</summary>
public sealed record InboxFile(string Name, DateTime Changed, long Size, DateTime Arrived, bool IsRead, bool IsToDo, bool IsThere = true);

/// <summary>
/// Remembers which files of one folder are new, read or to do. It writes only its own list, never into the folder.
/// Not for use by several threads at once, except <see cref="Look"/>.
/// </summary>
public sealed class Inbox
{
    public const int MaxFiles = 20_000;
    private const int MaxGone = 2_000;

    private readonly string _store;
    private readonly Dictionary<string, InboxFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private bool _looked;

    public string? Folder { get; private set; }

    /// <summary>The files that are in the folder, the latest arrival first.</summary>
    public IReadOnlyList<InboxFile> Files =>
        [.. _files.Values.Where(f => f.IsThere).OrderByDescending(f => f.Arrived).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)];

    public int Unread => _files.Values.Count(f => f is { IsThere: true, IsRead: false });

    public Inbox(string store)
    {
        _store = store;
        try
        {
            foreach (var line in File.ReadLines(store)) Read(line.Split('\t'));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The first run, or no access: start with nothing.
        }
        if (Folder is null) _files.Clear();
    }

    private void Read(string[] line)
    {
        switch (line)
        {
            case ["folder", var looked, var folder] when Path.IsPathFullyQualified(folder):
                (Folder, _looked) = (folder, looked == "1");
                break;
            case ["file", var changed, var size, var arrived, var read, var todo, var there, { Length: > 0 } name] when
                _files.Count < MaxFiles + MaxGone && Time(changed) is { } c && Time(arrived) is { } a && long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var s) &&
                Path.GetFileName(name) == name:
                _files[name] = new InboxFile(name, c, s, a, read == "1", todo == "1", there == "1");
                break;
        }
    }

    private static DateTime? Time(string ticks) => long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= DateTime.MaxValue.Ticks
        ? new DateTime(value, DateTimeKind.Utc) : null;

    private void Save()
    {
        string Line(InboxFile f) => string.Create(CultureInfo.InvariantCulture,
            $"file\t{f.Changed.Ticks}\t{f.Size}\t{f.Arrived.Ticks}\t{(f.IsRead ? 1 : 0)}\t{(f.IsToDo ? 1 : 0)}\t{(f.IsThere ? 1 : 0)}\t{f.Name}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_store)!);
            File.WriteAllLines(_store + ".new", Folder is null ? [] : [$"folder\t{(_looked ? 1 : 0)}\t{Folder}", .. _files.Values.Select(Line)]);
            File.Move(_store + ".new", _store, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The list still works until the program ends.
        }
    }

    /// <summary>Watches another folder, or none. What was known about the old one is forgotten.</summary>
    public void Watch(string? folder)
    {
        Folder = folder is null ? null : Path.GetFullPath(folder);
        _looked = false;
        _files.Clear();
        Save();
    }

    /// <summary>Lists the PDFs of a folder, without its subfolders, or the ones that changed last when there are very many. Can take long when a server does not answer.</summary>
    public static IReadOnlyList<FoundFile> Look(string folder)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        var latest = new PriorityQueue<FoundFile, DateTime>();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            if (!file.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || file.Name.AsSpan().ContainsAny('\t', '\n', '\r')) continue;
            var found = new FoundFile(file.Name, file.LastWriteTimeUtc, file.Length);
            // Never keeps more than it returns, however many there are.
            if (latest.Count < MaxFiles) latest.Enqueue(found, found.Changed);
            else latest.EnqueueDequeue(found, found.Changed);
        }
        return [.. latest.UnorderedItems.Select(i => i.Element).OrderByDescending(f => f.Changed)];
    }

    /// <summary>Takes in what is in the folder now. Gives the files that became unread, and says whether anything changed.</summary>
    public (IReadOnlyList<string> New, bool Changed) Update(IReadOnlyList<FoundFile> found, DateTime now)
    {
        var fresh = new List<string>();
        var changed = !_looked;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in found)
        {
            names.Add(file.Name);
            if (!_files.TryGetValue(file.Name, out var known))
            {
                // What was there before the user chose the folder is not news.
                _files[file.Name] = new InboxFile(file.Name, file.Changed, file.Size, _looked ? now : file.Changed, !_looked, false);
                if (_looked) fresh.Add(file.Name);
            }
            else if (known.Changed != file.Changed || known.Size != file.Size)
            {
                // A file that is still being copied grows while it stays unread. That is one arrival.
                var isNews = known.IsRead || !known.IsThere;
                _files[file.Name] = known with { Changed = file.Changed, Size = file.Size, IsThere = true, IsRead = false, Arrived = isNews ? now : known.Arrived };
                if (isNews) fresh.Add(file.Name);
            }
            else if (!known.IsThere) _files[file.Name] = known with { IsThere = true };
            else continue;
            changed = true;
        }
        // Files can vanish for a moment while another program saves them, so what is known about them stays for a while.
        foreach (var file in _files.Values.Where(f => f.IsThere && !names.Contains(f.Name)).ToArray())
        {
            _files[file.Name] = file with { IsThere = false };
            changed = true;
        }
        foreach (var file in _files.Values.Where(f => !f.IsThere).OrderByDescending(f => f.Arrived).Skip(MaxGone).ToArray()) _files.Remove(file.Name);
        _looked = true;
        if (changed) Save();
        return (fresh, changed);
    }

    public bool SetRead(string name, bool read) => Set(name, f => f with { IsRead = read });
    public bool SetToDo(string name, bool todo) => Set(name, f => f with { IsToDo = todo });

    /// <summary>The user opened or saved this file, so the way it is now is not news.</summary>
    public bool Seen(FoundFile file, DateTime now)
    {
        if (Folder is null) return false;
        _files.TryAdd(file.Name, new InboxFile(file.Name, file.Changed, file.Size, _looked ? now : file.Changed, false, false));
        return Set(file.Name, f => f with { Changed = file.Changed, Size = file.Size, IsRead = true, IsThere = true });
    }

    public void ReadAll()
    {
        foreach (var file in _files.Values.Where(f => !f.IsRead).ToArray()) _files[file.Name] = file with { IsRead = true };
        Save();
    }

    /// <summary>The name of a file when it is directly in the watched folder, else null.</summary>
    public string? NameOf(string path) =>
        Folder is not null && Path.GetDirectoryName(path) is { } folder && PageTools.SamePath(folder, Folder) ? Path.GetFileName(path) : null;

    private bool Set(string name, Func<InboxFile, InboxFile> change)
    {
        if (!_files.TryGetValue(name, out var file) || change(file) is var next && next == file) return false;
        _files[name] = next;
        Save();
        return true;
    }
}
