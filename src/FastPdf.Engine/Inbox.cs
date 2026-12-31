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
    private DateTime? _omittedThrough;
    private string[]? _previous;
    private bool _unreadable;
    public Exception? SaveProblem { get; private set; }
    public bool Limited => _omittedThrough.HasValue;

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
            _previous = [.. File.ReadLines(store).Take(MaxFiles + MaxGone + 3)];
            if (_previous.Length > MaxFiles + MaxGone + 2) throw new IOException("收件匣清單過大，已保留原檔。");
            foreach (var line in _previous) Read(line.Split('\t'));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SaveProblem = e;
            _unreadable = true;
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
            case ["omitted", var ticks]:
                _omittedThrough = Time(ticks);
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
        if (_unreadable) return;
        var draft = $"{_store}.{Guid.NewGuid():N}.new";
        var own = false;
        string Line(InboxFile f) => string.Create(CultureInfo.InvariantCulture,
            $"file\t{f.Changed.Ticks}\t{f.Size}\t{f.Arrived.Ticks}\t{(f.IsRead ? 1 : 0)}\t{(f.IsToDo ? 1 : 0)}\t{(f.IsThere ? 1 : 0)}\t{f.Name}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_store)!);
            using var guard = new FileStream(_store + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string[] lines = Folder is null ? [] : [$"folder\t{(_looked ? 1 : 0)}\t{Folder}", .. _files.Values.Select(Line)];
            if (_omittedThrough is { } cutoff) lines = [.. lines, FormattableString.Invariant($"omitted\t{cutoff.Ticks}")];
            // Only the writer that made this draft may replace the list it originally read.
            using (var file = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                own = true;
                if (_previous is not null && !File.ReadLines(_store).SequenceEqual(_previous))
                    throw new IOException("收件匣清單已被其他視窗變更。");
                using var writer = new StreamWriter(file);
                foreach (var line in lines) writer.WriteLine(line);
            }
            File.Move(draft, _store, overwrite: _previous is not null);
            own = false;
            _previous = lines;
            SaveProblem = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SaveProblem = e;
        }
        finally { if (own) PdfDocument.TryDelete(draft); }
    }

    /// <summary>Watches another folder, or none. What was known about the old one is forgotten.</summary>
    public void Watch(string? folder)
    {
        if (folder is not null && Folder is not null && PageTools.SamePath(folder, Folder)) return;
        Folder = folder is null ? null : Path.GetFullPath(folder);
        _omittedThrough = null;
        _looked = false;
        _files.Clear();
        Save();
    }

    /// <summary>Lists the PDFs of a folder, without its subfolders, or the ones that changed last when there are very many. Can take long when a server does not answer.</summary>
    public static IReadOnlyList<FoundFile> Look(string folder, IReadOnlySet<string>? marked = null)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        var files = new DirectoryInfo(folder).EnumerateFiles("*", options)
            .Where(f => f.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && !f.Name.AsSpan().ContainsAny('\t', '\n', '\r'))
            .Select(f => new FoundFile(f.Name, f.LastWriteTimeUtc, f.Length));
        return Latest(files, marked, MaxFiles);
    }

    public IReadOnlySet<string> Marked() => _files.Values.Where(f => f.IsToDo || !f.IsRead).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private sealed class Listing : List<FoundFile>
    {
        public DateTime? OmittedThrough { get; set; }
    }

    internal static IReadOnlyList<FoundFile> Latest(IEnumerable<FoundFile> files, IReadOnlySet<string>? marked, int limit)
    {
        var latest = new PriorityQueue<FoundFile, (bool Marked, DateTime Changed)>();
        var result = new Listing();
        foreach (var file in files)
        {
            var priority = (marked?.Contains(file.Name) == true, file.Changed);
            if (latest.Count < limit) latest.Enqueue(file, priority);
            else
            {
                var left = latest.EnqueueDequeue(file, priority);
                if (result.OmittedThrough is null || left.Changed > result.OmittedThrough) result.OmittedThrough = left.Changed;
            }
        }
        result.AddRange(latest.UnorderedItems.Select(i => i.Element).OrderByDescending(f => f.Changed));
        return result;
    }

    /// <summary>Takes in what is in the folder now. Gives the files that became unread, and says whether anything changed.</summary>
    public (IReadOnlyList<string> New, bool Changed) Update(IReadOnlyList<FoundFile> found, DateTime now)
    {
        var fresh = new List<string>();
        var omitted = (found as Listing)?.OmittedThrough;
        var changed = !_looked || _omittedThrough != omitted;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in found)
        {
            names.Add(file.Name);
            if (!_files.TryGetValue(file.Name, out var known))
            {
                // What was there before the user chose the folder is not news.
                var isNew = _looked && (_omittedThrough is null || file.Changed > _omittedThrough);
                _files[file.Name] = new InboxFile(file.Name, file.Changed, file.Size, isNew ? now : file.Changed, !isNew, false);
                if (isNew) fresh.Add(file.Name);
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
        foreach (var file in _files.Values.Where(f => !f.IsThere).OrderByDescending(f => f.IsToDo).ThenByDescending(f => f.Arrived).Skip(MaxGone).ToArray()) _files.Remove(file.Name);
        _omittedThrough = omitted;
        _looked = true;
        if (changed || SaveProblem is not null)
        {
            var before = SaveProblem;
            Save();
            changed |= before?.HResult != SaveProblem?.HResult;
        }
        return (fresh, changed);
    }

    public bool SetRead(string name, bool read) => Set(name, f => f with { IsRead = read });
    public bool SetToDo(string name, bool todo) => Set(name, f => f with { IsToDo = todo });

    /// <summary>The user opened or saved this file, so the way it is now is not news.</summary>
    public bool Seen(FoundFile file, DateTime now)
    {
        if (Folder is null) return false;
        if (!_files.ContainsKey(file.Name) && _files.Count >= MaxFiles + MaxGone) return false;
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
