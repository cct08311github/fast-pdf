using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FastPdf.Engine;

/// <summary>What a step back or forward changed.</summary>
public readonly record struct PageChange(int Page, bool AllPages);

/// <summary>The change would have altered other parts of the page, so it was not made.</summary>
public sealed class ContentChangeException(string message) : InvalidOperationException(message);

/// <summary>
/// Small changes are made in the open document. Changing what is already on a page means rewriting the file, so that
/// makes a new version of it in a temporary file. Undo goes back to the version before.
/// </summary>
public sealed partial class PdfDocument
{
    private const int MaxVersions = 20;

    /// <summary>One file as PDFium has it open.</summary>
    private sealed unsafe class FileVersion(IByteSource source, PdfDocument? owner = null)
    {
        private const int FormInfoBytes = 1024;
        private GCHandle _handle;
        private FileAccessStruct* _access;
        private void* _formInfo;

        public IByteSource Source { get; } = source;
        public nint Doc { get; private set; }
        public nint Form { get; private set; }

        /// <summary>Fonts that were added to this version, by their key.</summary>
        public Dictionary<string, nint> Fonts { get; } = [];

        /// <summary>Annotations that are hidden until a save really takes them out.</summary>
        public HashSet<(int Page, int Index)> Deleted { get; } = [];

        public void Open(string? password)
        {
            _handle = GCHandle.Alloc(this);
            _access = (FileAccessStruct*)NativeMemory.AllocZeroed((nuint)sizeof(FileAccessStruct));
            _access->FileLen = new CULong((nuint)Source.Length);
            _access->GetBlock = &ReadBlock;
            _access->Param = (void*)GCHandle.ToIntPtr(_handle);

            Doc = Native.FPDF_LoadCustomDocument(_access, password);
            if (Doc != 0) return;
            var code = Native.FPDF_GetLastError().Value;
            Free();
            throw new PdfOpenException(Source.LastError is not null ? OpenError.File : code switch
            {
                2 => OpenError.File,
                3 => OpenError.Format,
                4 => OpenError.Password,
                5 => OpenError.Security,
                _ => OpenError.Other,
            }, Source.LastError);
        }

        /// <summary>Starts an empty document instead of opening one.</summary>
        public void Create() => Doc = Native.FPDF_CreateNewDocument();

        public void OpenForm()
        {
            if (Native.FPDF_GetFormType(Doc) == 0) return;
            // Version 1 with no callbacks: scripts and actions in the file never run.
            _formInfo = NativeMemory.AllocZeroed(FormInfoBytes);
            *(int*)_formInfo = 1;
            Form = Native.FPDFDOC_InitFormFillEnvironment(Doc, _formInfo);
        }

        public void Free()
        {
            if (Form != 0) Native.FPDFDOC_ExitFormFillEnvironment(Form);
            foreach (var font in Fonts.Values) Native.FPDFFont_Close(font);
            Fonts.Clear();
            if (Doc != 0) Native.FPDF_CloseDocument(Doc);
            Form = Doc = 0;
            NativeMemory.Free(_formInfo);
            NativeMemory.Free(_access);
            _formInfo = null;
            _access = null;
            if (_handle.IsAllocated) _handle.Free();
        }

        private void CountFailedRead()
        {
            if (owner is not null) owner._failedReads++;
        }

        // An exception must never cross into PDFium, so it becomes the failure value.
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int ReadBlock(void* param, CULong position, byte* buffer, CULong size)
        {
            var version = (FileVersion)GCHandle.FromIntPtr((nint)param).Target!;
            if (size.Value > int.MaxValue) return 0;
            try
            {
                if (version.Source.Read((long)position.Value, new Span<byte>(buffer, (int)size.Value))) return 1;
            }
            catch (Exception) { }
            // PDFium carries on as if the part were not in the file. A damaged file also asks for parts past its end.
            if ((ulong)position.Value + size.Value <= (ulong)version.Source.Length) version.CountFailedRead();
            return 0;
        }
    }

    private readonly List<FileVersion> _versions = [];
    private readonly SemaphoreSlim _rewriting = new(1, 1);

    /// <summary>Counts every change, also undo and redo, to notice one that happens during a rewrite.</summary>
    private int _changes;

    /// <summary>Another number after every change. Work that takes long keeps it to know whether the pages are still the same.</summary>
    public Task<int> GetRevisionAsync(CancellationToken ct = default) => PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => _changes, ct);

    /// <summary>
    /// Makes a new version of the file. <paramref name="rewrite"/> gets the path to read and the path to write.
    /// <paramref name="finish"/> runs with the new version in place; when it fails, the old version comes back.
    /// </summary>
    private async Task RewriteAsync(int page, bool allPages, Func<string, string, Task> rewrite, Action<FileVersion>? finish, CancellationToken ct, int? expected = null)
    {
        await _rewriting.WaitAsync(ct).ConfigureAwait(false);
        var input = TemporaryPath();
        var output = TemporaryPath();
        FileVersion? next = null;
        var isUsed = false;
        try
        {
            var stamp = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
            {
                ThrowIfClosed();
                if (expected is { } revision && _changes != revision) throw new InvalidOperationException("處理時文件又有其他修改，請再試一次。");
                WriteTo(input);
                return _changes;
            }, ct).ConfigureAwait(false);
            await rewrite(input, output).ConfigureAwait(false);
            next = new FileVersion(await Task.Run(() => new TemporaryFileSource(output), ct).ConfigureAwait(false), this);
            await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
            {
                ThrowIfClosed();
                if (_changes != stamp) throw new InvalidOperationException("處理時文件又有其他修改，請再試一次。");
                next.Open(_password);
                next.OpenForm();
                if (Native.FPDF_GetPageCount(next.Doc) != PageCount || Native.FPDF_GetSecurityHandlerRevision(next.Doc) >= 0 != IsEncrypted)
                    throw new ContentChangeException("修改後的檔案和原檔不一致，已放棄這次修改。");
                var before = _version;
                // They were written along, still hidden.
                next.Deleted.UnionWith(before.Deleted);
                _version = next;
                try { finish?.Invoke(before); }
                catch
                {
                    _version = before;
                    throw;
                }
                _versions.Add(next);
                isUsed = true;
                Record(new Edit(page, null, null, before, next, allPages));
                ForgetText(page, allPages);
            }).ConfigureAwait(false);
        }
        catch (PdfOpenException e)
        {
            throw new ContentChangeException($"修改後的檔案打不開（{e.Error}），已放棄這次修改。");
        }
        finally
        {
            try
            {
                if (next is not null && !isUsed)
                {
                    await PdfWorker.Shared.RunAsync(PdfPriority.Visible, next.Free).ConfigureAwait(false);
                    await next.Source.DisposeAsync().ConfigureAwait(false);
                }
                TryDelete(input);
                if (!isUsed) TryDelete(output);
            }
            finally
            {
                _rewriting.Release();
            }
        }
    }

    private static string TemporaryPath() => Path.Combine(Path.GetTempPath(), $"FastPdf-{Guid.NewGuid():N}.tmp");

    /// <summary>Removes copies that a run left behind when it did not end normally. Files in use stay.</summary>
    public static void RemoveOldTemporaryFiles()
    {
        // Some helper files have a further ending, and they can hold the contents of a page.
        foreach (var path in Directory.EnumerateFiles(Path.GetTempPath(), "FastPdf-*.tmp*"))
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddHours(-1)) TryDelete(path);
    }

    private void ForgetText(int page, bool allPages)
    {
        if (allPages)
        {
            _textCache.Clear();
            _textCacheSize = 0;
        }
        else if (_textCache.Remove(page, out var old)) _textCacheSize -= old.Text.Length;
    }

    /// <summary>Drops the oldest steps when there are too many versions, and closes versions that no step needs.</summary>
    private void TrimVersions()
    {
        while (_edits.Count(e => e.After is not null) > MaxVersions)
        {
            var drop = _edits.FindIndex(e => e.After is not null) + 1;
            _edits.RemoveRange(0, drop);
            _editsDone -= drop;
            _editsSaved = _editsSaved < drop ? -1 : _editsSaved - drop;
            _editsWritten = _editsWritten < drop ? -1 : _editsWritten - drop;
        }
        var used = _edits.SelectMany(e => new[] { e.Before, e.After }).Append(_version).ToHashSet();
        foreach (var version in _versions.Where(v => !used.Contains(v)).ToArray())
        {
            _versions.Remove(version);
            version.Free();
            _ = version.Source.DisposeAsync().AsTask();
        }
    }
}
