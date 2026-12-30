namespace FastPdf.Engine;

public enum PageToolError { FileExists, ReplacesSource, Encrypted, NotAllowed, NotStarted, Failed, TooMuch }

/// <summary>The page tool stopped. With <see cref="PageToolError.Failed"/> the message comes from qpdf.</summary>
public sealed class PageToolException(PageToolError error, string message) : IOException(message)
{
    public PageToolError Error { get; } = error;
}

/// <summary>
/// Merging, splitting and reordering, done by the separate program qpdf. The result is always a new file: it is
/// written under a temporary name, opened again to check it, and only then gets its real name.
/// </summary>
public sealed class PageTools(Qpdf qpdf)
{
    public PageTools(string path) : this(new Qpdf(path)) { }

    /// <summary>Gives a finished file its name. An old file with that name keeps its permissions.</summary>
    public static Task<string?> PutInPlaceAsync(string draft, string path) => PdfDocument.KeptNoteAsync(PdfDocument.PutInPlaceAsync(draft, path, overwrite: true));

    public bool IsInstalled => qpdf.IsInstalled;

    /// <summary>Joins whole files. Bookmarks come from the first one.</summary>
    public async Task MergeAsync(IReadOnlyList<string> files, string output, bool overwrite, CancellationToken ct = default,
        Func<string[], Task>? checkInputs = null)
    {
        if (files.Count < 2) throw new ArgumentException("At least two files are needed.", nameof(files));
        if (files.Any(f => SamePath(f, output))) throw new PageToolException(PageToolError.ReplacesSource, "The new file cannot replace one of its sources.");
        var pages = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (checkInputs is not null) await checkInputs([file]).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var source = await PdfDocument.OpenAsync(file, prefetch: false).ConfigureAwait(false);
            pages += source.PageCount;
            var blocked = source.IsEncrypted;
            await source.CloseAsync().ConfigureAwait(false);
            if (blocked) throw new PageToolException(PageToolError.Encrypted, $"{Path.GetFileName(file)}: encrypted files cannot be merged.");
        }
        List<string> arguments = [Path.GetFullPath(files[0]), "--pages", "."];
        arguments.AddRange(files.Skip(1).Select(Path.GetFullPath));
        arguments.Add("--");
        // The separate page tool reopens the sources after the validation pass.
        if (checkInputs is not null) await checkInputs([.. files]).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await RunAsync(arguments, null, output, overwrite, pages, encrypted: false, ct).ConfigureAwait(false);
    }

    /// <summary>Writes the given pages, in the given order, to a new file. An encrypted file stays encrypted.</summary>
    /// <param name="source">Only read. It must not have unsaved changes, because the file on disk is used.</param>
    public Task ExtractAsync(PdfDocument source, IEnumerable<int> pages, string output, bool overwrite, CancellationToken ct = default)
    {
        if (!source.CanChangePages) throw new PageToolException(PageToolError.NotAllowed, "This PDF does not allow changing its pages.");
        if (source.IsModified) throw new InvalidOperationException("Save the annotations first.");
        if (SamePath(source.FilePath, output)) throw new PageToolException(PageToolError.ReplacesSource, "The new file cannot replace its source.");
        var ranges = PageRanges.Join(pages);
        if (ranges.Count == 0 || ranges.Any(r => r.First < 1 || r.Last > source.PageCount)) throw new ArgumentOutOfRangeException(nameof(pages));
        var path = Path.GetFullPath(source.FilePath);
        return RunAsync([path, "--pages", ".", string.Join(',', ranges), "--"], source.Password, output, overwrite,
            ranges.Sum(r => r.Count), source.IsEncrypted, ct);
    }

    /// <summary>Writes one new file per part. Nothing is written when any of the names is already taken.</summary>
    public async Task<IReadOnlyList<string>> SplitAsync(PdfDocument source, IReadOnlyList<PageRange> parts, string folder,
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var name = Path.GetFileNameWithoutExtension(source.FilePath);
        var digits = parts.Count.ToString().Length;
        var outputs = parts.Select((p, i) => Path.Combine(folder, $"{name}-{(i + 1).ToString().PadLeft(digits, '0')}（{p}）.pdf")).ToArray();
        if (outputs.FirstOrDefault(File.Exists) is { } taken) throw new PageToolException(PageToolError.FileExists, Path.GetFileName(taken));
        var done = 0;
        try
        {
            while (done < parts.Count)
            {
                var part = parts[done];
                await ExtractAsync(source, Enumerable.Range(part.First, part.Count), outputs[done], overwrite: false, ct).ConfigureAwait(false);
                done++;
                progress?.Report(done);
            }
        }
        catch
        {
            // Half a set of parts would look like a complete one.
            foreach (var path in outputs.Take(done)) PdfDocument.TryDelete(path);
            throw;
        }
        return outputs;
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private async Task RunAsync(IEnumerable<string> arguments, string? password, string output, bool overwrite, int pages, bool encrypted, CancellationToken ct)
    {
        output = Path.GetFullPath(output);
        if (!overwrite && File.Exists(output)) throw new PageToolException(PageToolError.FileExists, Path.GetFileName(output));
        var temp = Path.Combine(Path.GetDirectoryName(output)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await qpdf.RunAsync([.. arguments, temp], password, ct).ConfigureAwait(false);
            await CheckAsync(temp, password, pages, encrypted).ConfigureAwait(false);
            // Validation can take time. Once replacement starts it must finish or roll back.
            ct.ThrowIfCancellationRequested();
            await PdfDocument.PutInPlaceAsync(temp, output, overwrite).ConfigureAwait(false);
        }
        finally
        {
            PdfDocument.TryDelete(temp);
        }
    }

    private static async Task CheckAsync(string path, string? password, int pages, bool encrypted)
    {
        PdfDocument result;
        try { result = await PdfDocument.OpenAsync(path, password, prefetch: false).ConfigureAwait(false); }
        catch (PdfOpenException e) { throw new PageToolException(PageToolError.Failed, $"The new file cannot be opened: {e.Error}"); }
        var ok = result.PageCount == pages && result.IsEncrypted == encrypted;
        await result.CloseAsync().ConfigureAwait(false);
        if (!ok) throw new PageToolException(PageToolError.Failed, "The new file does not have the expected pages.");
    }
}
