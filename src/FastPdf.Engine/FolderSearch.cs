using System.Runtime.CompilerServices;

namespace FastPdf.Engine;

/// <summary>What a search found in one file, or why the file or folder could not be read.</summary>
/// <param name="More">There are more hits than the ones listed.</param>
/// <param name="PagesWithoutText">Pages that cannot be searched, because they are pictures or damaged.</param>
public sealed record FileSearch(string Path, IReadOnlyList<SearchHit> Hits, bool More, int Pages, int PagesWithoutText, Exception? Problem = null);

/// <summary>
/// Searches all PDFs of a folder. The text is kept in memory, never on the disk, so that the next search in the same
/// folder only opens the files that have the words in them.
/// </summary>
public sealed class FolderSearch
{
    public const int MaxHitsPerFile = 200;
    private const int ReadAhead = 3, Deepest = 40, MostFolders = 100_000, MostFiles = 200_000;
    private const long MaxRemembered = 100_000_000;

    private sealed record Known(long Length, DateTime Written, string[] Pages);

    private sealed record Opened(string Path, PdfDocument? Document, Known? Known, (long, DateTime) Stamp, Exception? Problem, bool Cacheable = true);

    private readonly Dictionary<string, Known> _known = new(StringComparer.OrdinalIgnoreCase);
    private long _remembered;

    /// <summary>Lists the PDFs of a folder. Folders that cannot be read go to <paramref name="problems"/>.</summary>
    /// <param name="mayFollow">
    /// Says whether a file that is a link may be read. One that may not goes to <paramref name="problems"/>. Without it
    /// links are read like other files.
    /// </param>
    public static List<string> ListFiles(string folder, bool deep, List<FileSearch> problems, CancellationToken ct,
        Func<string, bool>? mayFollow = null)
    {
        var files = new List<string>();
        var folders = new Stack<(string Path, int Depth)>([(Path.GetFullPath(folder), 0)]);
        int seen = 0, discovered = 1;
        bool IsPdf(FileInfo entry)
        {
            ct.ThrowIfCancellationRequested();
            return Path.GetExtension(entry.Name).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        }
        void Omitted(string path, string reason) => problems.Add(new FileSearch(path, [], false, 0, 0, new IOException(reason)));
        var reached = false;
        while (folders.TryPop(out var place))
        {
            var (next, depth) = place;
            ct.ThrowIfCancellationRequested();
            try
            {
                var directory = new DirectoryInfo(next);
                var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 };
                foreach (var file in directory.EnumerateFiles("*", options).Where(IsPdf).Take(MostFiles - seen + 1)
                    .OrderBy(f => f.FullName, StringComparer.CurrentCultureIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    if (seen == MostFiles)
                    {
                        Omitted(next, "PDF 太多，其餘的沒有搜尋。請改選比較小的資料夾。");
                        return files;
                    }
                    seen++;
                    try
                    {
                        if (mayFollow is null || !IsLink(file) || mayFollow(file.FullName)) files.Add(file.FullName);
                        else Omitted(file.FullName, "這個檔案是連結，指向網路或無法確認的位置，沒有搜尋。請直接搜尋那個資料夾。");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        problems.Add(new FileSearch(file.FullName, [], false, 0, 0, e));
                    }
                }
                if (!deep || reached) continue;
                var children = new List<string>();
                foreach (var inside in directory.EnumerateDirectories("*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    if (discovered + problems.Count >= MostFolders + MostFiles)
                    {
                        Omitted(next, "項目太多，其餘的沒有搜尋。請改選比較小的資料夾。");
                        return files;
                    }
                    try
                    {
                        if (inside.Attributes.HasFlag(FileAttributes.ReparsePoint) && inside.LinkTarget is not null)
                        {
                            Omitted(inside.FullName, "未搜尋連結的資料夾。");
                            continue;
                        }
                        if (depth == Deepest)
                        {
                            Omitted(next, "資料夾的層數太多，更深的沒有搜尋。");
                            break;
                        }
                        if (discovered == MostFolders)
                        {
                            Omitted(next, "資料夾太多，其餘的沒有搜尋。請改選比較小的資料夾。");
                            reached = true;
                            break;
                        }
                        children.Add(inside.FullName);
                        discovered++;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        problems.Add(new FileSearch(inside.FullName, [], false, 0, 0, e));
                    }
                }
                foreach (var child in children.OrderDescending(StringComparer.CurrentCultureIgnoreCase)) folders.Push((child, depth + 1));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                problems.Add(new FileSearch(next, [], false, 0, 0, e));
            }
        }
        return files;
    }

    /// <summary>
    /// The attributes came with the list, so an ordinary file costs no further look. Files that a cloud drive keeps
    /// offline and deduplicated files have the attribute too, but lead nowhere else.
    /// </summary>
    private static bool IsLink(FileInfo file)
    {
        if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        try { return file.LinkTarget is not null; }
        // Where it leads is then unknown, which the caller has to decide about.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public static bool HasQuery(string text) => !string.IsNullOrWhiteSpace(text) && FoldedText.FoldQuery(text).Length > 0;

    /// <summary>Gives a result for every file, in the order of the list. Not for two searches at the same time.</summary>
    public async IAsyncEnumerable<FileSearch> SearchAsync(string query, IReadOnlyList<string> files, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var folded = FoldedText.FoldQuery(query);
        if (folded.Length == 0) yield break;
        // Files on a server take long to arrive, so the next ones are already on their way while one is searched.
        var coming = new Queue<Task<Opened>>();
        var next = 0;
        try
        {
            while (true)
            {
                while (coming.Count < ReadAhead && next < files.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = files[next++];
                    var known = _known.GetValueOrDefault(path);
                    coming.Enqueue(Task.Run(() => OpenAsync(path, known, folded), CancellationToken.None));
                }
                if (coming.Count == 0) break;
                ct.ThrowIfCancellationRequested();
                var opened = await coming.Peek().WaitAsync(ct).ConfigureAwait(false);
                var result = await SearchAsync(opened, query, folded, ct).ConfigureAwait(false);
                _ = coming.Dequeue();
                if (opened.Document is { } done) await done.CloseAsync().ConfigureAwait(false);
                yield return result;
            }
        }
        finally
        {
            foreach (var task in coming) _ = Task.Run(() => CloseAsync(task));
        }

        static async Task CloseAsync(Task<Opened> task)
        {
            if ((await task.ConfigureAwait(false)).Document is { } document) await document.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<Opened> OpenAsync(string path, Known? known, string folded)
    {
        try
        {
            var info = new FileInfo(path);
            // A link's own size and time need not change when its target changes.
            var cacheable = !IsLink(info);
            if (!cacheable) known = null;
            var stamp = (info.Length, info.LastWriteTimeUtc);
            if (known is not null && (known.Length, known.Written) != stamp) known = null;
            if (known is not null && !known.Pages.Any(p => p.Contains(folded, StringComparison.Ordinal))) return new Opened(path, null, known, stamp, null);
            var source = new ChunkedFileSource(path);
            // Waiting here keeps a slow server from holding up the pages that the user is reading.
            try { await source.Prefetch.ConfigureAwait(false); }
            catch
            {
                await source.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new Opened(path, await PdfDocument.OpenAsync(source, path, null).ConfigureAwait(false), known, stamp, null, cacheable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PdfOpenException)
        {
            return new Opened(path, null, null, default, e);
        }
    }

    private async Task<FileSearch> SearchAsync(Opened file, string query, string folded, CancellationToken ct)
    {
        if (file.Problem is not null) return new FileSearch(file.Path, [], false, 0, 0, file.Problem);
        if (!file.Cacheable && _known.Remove(file.Path, out var previous)) _remembered -= Size(previous);
        if (file.Document is not { } document) return new FileSearch(file.Path, [], false, file.Known!.Pages.Length, file.Known.Pages.Count(p => p.Length == 0));
        var hits = new List<SearchHit>();
        // The file can have changed between looking at its date and opening it.
        if (file.Known is { } old && old.Pages.Length != document.PageCount) file = file with { Known = null };
        var texts = file.Known?.Pages.ToArray() ?? new string[document.PageCount];
        var (empty, size) = (0, 0L);
        try
        {
            for (var page = 0; page < document.PageCount; page++)
            {
                ct.ThrowIfCancellationRequested();
                if (file.Known is not null && !texts[page].Contains(folded, StringComparison.Ordinal)) continue;
                var found = await document.SearchPageAsync(page, query, ct).ConfigureAwait(false);
                if (found.Text.Length == 0) empty++;
                size += found.Text.Length;
                texts[page] = size <= MaxRemembered ? found.Text : "";
                // One more than is shown tells that there are more.
                hits.AddRange(found.Hits.Take(MaxHitsPerFile + 1 - hits.Count));
                document.ThrowIfIncomplete();
                if (hits.Count > MaxHitsPerFile && file.Known is not null) break;
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            return new FileSearch(file.Path, hits.Count > MaxHitsPerFile ? hits[..MaxHitsPerFile] : hits, hits.Count > MaxHitsPerFile, document.PageCount, 0, e);
        }
        if (file.Cacheable && file.Known is null && size <= MaxRemembered) Remember(file, texts);
        var more = hits.Count > MaxHitsPerFile;
        return new FileSearch(file.Path, more ? hits[..MaxHitsPerFile] : hits, more, texts.Length, file.Known is null ? empty : texts.Count(t => t.Length == 0));
    }

    private void Remember(Opened file, string[] texts)
    {
        if (_known.Remove(file.Path, out var old)) _remembered -= Size(old);
        var known = new Known(file.Stamp.Item1, file.Stamp.Item2, texts);
        if (_remembered + Size(known) > MaxRemembered) return;
        _known[file.Path] = known;
        _remembered += Size(known);
    }

    private static long Size(Known k) => k.Pages.Sum(p => (long)p.Length) + k.Pages.Length;
}
