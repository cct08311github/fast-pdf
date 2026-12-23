using System.Diagnostics;
using System.Text;

namespace FastPdf.Engine;

public enum PageToolError { FileExists, ReplacesSource, Encrypted, NotAllowed, NotStarted, Failed }

/// <summary>The page tool stopped. With <see cref="PageToolError.Failed"/> the message comes from qpdf.</summary>
public sealed class PageToolException(PageToolError error, string message) : IOException(message)
{
    public PageToolError Error { get; } = error;
}

/// <summary>
/// Merging, splitting and reordering, done by the separate program qpdf. The result is always a new file: it is
/// written under a temporary name, opened again to check it, and only then gets its real name.
/// </summary>
public sealed class PageTools(string qpdf)
{
    private const int Finished = 0, FinishedWithWarnings = 3;

    public bool IsInstalled => File.Exists(qpdf);

    /// <summary>Joins whole files. Bookmarks come from the first one.</summary>
    public async Task MergeAsync(IReadOnlyList<string> files, string output, bool overwrite, CancellationToken ct = default)
    {
        if (files.Count < 2) throw new ArgumentException("At least two files are needed.", nameof(files));
        if (files.Any(f => SamePath(f, output))) throw new PageToolException(PageToolError.ReplacesSource, "The new file cannot replace one of its sources.");
        var pages = 0;
        foreach (var file in files)
        {
            var source = await PdfDocument.OpenAsync(file, prefetch: false).ConfigureAwait(false);
            pages += source.PageCount;
            var blocked = source.IsEncrypted;
            await source.CloseAsync().ConfigureAwait(false);
            if (blocked) throw new PageToolException(PageToolError.Encrypted, $"{Path.GetFileName(file)}: encrypted files cannot be merged.");
        }
        List<string> arguments = [Path.GetFullPath(files[0]), "--pages", "."];
        arguments.AddRange(files.Skip(1).Select(Path.GetFullPath));
        arguments.Add("--");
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
            for (; done < parts.Count; done++)
            {
                var part = parts[done];
                await ExtractAsync(source, Enumerable.Range(part.First, part.Count), outputs[done], overwrite: false, ct).ConfigureAwait(false);
                progress?.Report(done + 1);
            }
        }
        catch
        {
            // Half a set of parts would look like a complete one.
            foreach (var path in outputs.Take(done)) File.Delete(path);
            throw;
        }
        return outputs;
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private async Task RunAsync(IEnumerable<string> arguments, string? password, string output, bool overwrite, int pages, bool encrypted, CancellationToken ct)
    {
        output = Path.GetFullPath(output);
        if (!overwrite && File.Exists(output)) throw new PageToolException(PageToolError.FileExists, Path.GetFileName(output));
        var temp = Path.Combine(Path.GetDirectoryName(output)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            var start = new ProcessStartInfo(qpdf)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false), WorkingDirectory = Path.GetDirectoryName(qpdf)!,
            };
            // Every value is its own argument, and every path is a full one, so a file name can never act as an option.
            if (password is not null) start.ArgumentList.Add("--password-file=-");
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(temp);

            using var process = Start(start);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var ignored = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            try
            {
                // The password goes through the input stream, because other programs can see the command line.
                if (password is not null) await process.StandardInput.WriteLineAsync(password.AsMemory(), ct).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            await ignored.ConfigureAwait(false);
            if (process.ExitCode is not (Finished or FinishedWithWarnings))
                throw new PageToolException(PageToolError.Failed, Shorten(await errors.ConfigureAwait(false), process.ExitCode));

            await CheckAsync(temp, password, pages, encrypted).ConfigureAwait(false);
            if (overwrite && File.Exists(output)) File.Replace(temp, output, null, ignoreMetadataErrors: true);
            else File.Move(temp, output, overwrite: false);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Windows refuses to start a program that is missing or blocked, or whose command line is too long.</summary>
    private static Process Start(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new PageToolException(PageToolError.NotStarted, start.FileName); }
        catch (System.ComponentModel.Win32Exception e) { throw new PageToolException(PageToolError.NotStarted, $"{start.FileName}: {e.NativeErrorCode}"); }
    }

    private static string Shorten(string errors, int code)
    {
        var first = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        return $"qpdf {code}: {(first.Length > 300 ? first[..300] : first)}";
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
