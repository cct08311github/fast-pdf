using System.Runtime.InteropServices;

namespace FastPdf.Engine;

/// <summary>The file was changed by someone else after it was opened.</summary>
public sealed class FileChangedException() : IOException("The file changed on disk after it was opened.");

/// <summary>An older version of a file stays beside it under another name, and the message says which.</summary>
/// <param name="saved">The new file is complete and in its place.</param>
public sealed class BackupKeptException(string message, bool saved, Exception? inner = null) : IOException(message, inner)
{
    public bool IsSaved => saved;
}

/// <summary>
/// The connection to the file was lost while it was read. PDFium then goes on as if the missing parts were not in the
/// file, so what it would write could lack pages or pictures.
/// </summary>
public sealed class IncompleteException(Exception? inner) : IOException("讀取這份檔案時連線中斷過，程式手上的內容可能不完整，所以沒有寫入任何檔案。", inner);

public sealed partial class PdfDocument
{
    private const long MemoryCopyLimit = 512L << 20;
    private const int SharingViolation = unchecked((int)0x80070020), LockViolation = unchecked((int)0x80070021);

    internal readonly record struct FileStamp(long Length, DateTime LastWriteUtc)
    {
        public static FileStamp Of(string path)
        {
            // Through an open file, because Windows remembers for some seconds what a server said about a path.
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new FileStamp(RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file));
        }
    }

    private readonly SemaphoreSlim _saving = new(1, 1);
    private FileStamp? _stamp;
    private volatile int _failedReads;
    private volatile int _knownFailedReads;

    /// <summary>Something could not be read, so the document may lack parts of its file until it is opened again.</summary>
    public bool IsIncomplete => _failedReads > _knownFailedReads;

    internal void ThrowIfIncomplete()
    {
        if (IsIncomplete) throw new IncompleteException(_source.LastError);
    }

    /// <summary>Whether the file is now another one than the one that was opened or saved. False when nobody can tell.</summary>
    public Task<bool> HasChangedOnDiskAsync() => Task.Run(() =>
    {
        // The path and stamp belong to the same completed save.
        if (!_saving.Wait(0)) return false;
        try { return _stamp is { } stamp && FileStamp.Of(FilePath) != stamp; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally { _saving.Release(); }
    });

    /// <summary>A server that does not answer is another problem than a file that is not there any more.</summary>
    private static void ThrowIfChanged(string path, FileStamp opened)
    {
        try
        {
            if (FileStamp.Of(path) != opened) throw new FileChangedException();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw new FileChangedException(); }
    }

    /// <summary>Replaces the file this document came from. The old file stays complete until the new one is checked.</summary>
    public async Task SaveAsync()
    {
        if (IsSigned) throw new InvalidOperationException("有數位簽章的 PDF 只能另存成其他檔案。");
        await _saving.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stamp is not { } opened) throw new InvalidOperationException("This document has no file.");
            ThrowIfIncomplete();
            await Task.Run(() => ThrowIfChanged(FilePath, opened)).ConfigureAwait(false);
            await WriteAsync(FilePath, overwrite: true, opened).ConfigureAwait(false);
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>Saves under another name, and carries on with that file.</summary>
    /// <param name="evenIncomplete">The user knows that parts may be missing, and wants the file all the same.</param>
    public async Task SaveAsAsync(string path, bool overwrite, bool evenIncomplete = false)
    {
        await _saving.WaitAsync().ConfigureAwait(false);
        try
        {
            path = Path.GetFullPath(path);
            var same = FilePath.Length > 0 && PageTools.SamePath(path, FilePath);
            if (same && IsSigned)
                throw new InvalidOperationException("有數位簽章的 PDF 只能另存成其他檔案。");
            if (same && evenIncomplete) throw new IOException("可能不完整的內容只能另存成其他檔案。");
            await WriteAsync(path, overwrite, same ? _stamp : null, evenIncomplete).ConfigureAwait(false);
        }
        finally
        {
            _saving.Release();
        }
    }

    private async Task WriteAsync(string path, bool overwrite, FileStamp? expected, bool evenIncomplete = false)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temp = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            var readsAtWrite = 0;
            var pages = await WriteCheckedAsync(temp, edits => _editsWritten = edits, evenIncomplete,
                () => readsAtWrite = _failedReads).ConfigureAwait(false);
            BackupKeptException? kept = null;
            await Task.Run(async () =>
            {
                var written = FileStamp.Of(temp);
                try { await PutInPlaceAsync(temp, path, overwrite, expected).ConfigureAwait(false); }
                catch (BackupKeptException e) when (e.IsSaved) { kept = e; }
                _stamp = await StampOfNewAsync(path).ConfigureAwait(false) ?? written;
            }).ConfigureAwait(false);
            await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
            {
                // Only now are the changes in the file. Until then, closing has to ask.
                FilePath = path;
                if (evenIncomplete) _knownFailedReads = readsAtWrite;
                _editsSaved = _editsWritten;
                _editsWritten = -1;
                // Edits made while the file was being written still have to be checked next time.
                if (!IsModified) _editedPages.ExceptWith(pages);
            }).ConfigureAwait(false);
            if (kept is not null) throw kept;
        }
        catch
        {
            await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => { _editsWritten = -1; }).ConfigureAwait(false);
            throw;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>The file is saved by now, so a virus scanner that holds it for a moment must not turn that into a failure.</summary>
    private static async Task<FileStamp?> StampOfNewAsync(string path)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try { return FileStamp.Of(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(100 * attempt).ConfigureAwait(false); }
        }
        return null;
    }

    /// <summary>Writes a complete file and opens it again to check it. Returns the pages it checked.</summary>
    /// <param name="onWritten">Told, on the PDFium thread, how many edits the file holds.</param>
    private async Task<int[]> WriteCheckedAsync(string temp, Action<int> onWritten, bool evenIncomplete = false, Action? afterCopy = null)
    {
        var deleted = Array.Empty<(int Page, int Index)>();
        var expected = new Dictionary<int, List<string>>();
        var fields = new Dictionary<int, List<string>>();
        var copy = await CopyAsync(PdfPriority.Visible, () =>
        {
            deleted = [.. _deleted];
            onWritten(_editsDone);
            foreach (var page in _editedPages) expected[page] = Describe(page);
            fields = _filledPages.ToDictionary(p => p, DescribeFields);
        }, onlyWhen: () => deleted.Length > 0, otherwise: () => WriteTo(temp, evenIncomplete), evenIncomplete, afterCopy).ConfigureAwait(false);

        if (copy is not null)
        {
            try
            {
                // Really take out what was deleted, in a copy, so that undo still works in the open document.
                await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
                {
                    foreach (var group in deleted.GroupBy(d => d.Page))
                        copy.WithPage(group.Key, page =>
                        {
                            foreach (var index in group.Select(d => d.Index).OrderDescending())
                                if (Native.FPDFPage_RemoveAnnot(page, index) == 0)
                                    throw new IOException("有一則標註無法從檔案移除，已放棄這次儲存。");
                            return true;
                        });
                    copy.WriteTo(temp);
                }).ConfigureAwait(false);
            }
            finally
            {
                await copy.CloseAsync().ConfigureAwait(false);
            }
        }

        PdfDocument check;
        try { check = await OpenAsync(temp, _password, prefetch: false).ConfigureAwait(false); }
        catch (PdfOpenException e) { throw new IOException("檢查時發現新寫的檔案打不開，已放棄這次儲存。", e); }
        try
        {
            if (check.PageCount != PageCount || check.IsEncrypted != IsEncrypted)
                throw new IOException("檢查時發現新寫的檔案和原檔不一致，已放棄這次儲存。");
            foreach (var (page, items) in expected)
            {
                var found = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => check.Describe(page)).ConfigureAwait(false);
                if (!found.SequenceEqual(items))
                    throw new IOException($"檢查時發現第 {page + 1} 頁的標註沒有正確寫入，已放棄這次儲存。");
            }
            foreach (var (page, items) in fields)
            {
                var found = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => check.DescribeFields(page)).ConfigureAwait(false);
                if (!found.SequenceEqual(items))
                    throw new IOException($"檢查時發現第 {page + 1} 頁的表單內容沒有正確寫入，已放棄這次儲存。");
            }
            check.ThrowIfIncomplete();
        }
        finally
        {
            await check.CloseAsync().ConfigureAwait(false);
        }
        return [.. expected.Keys];
    }

    /// <summary>A separate document with the same content as now, so that work such as printing is not affected by later edits.</summary>
    public async Task<PdfDocument> CopyAsync() =>
        (await CopyAsync(PdfPriority.Print, () => { }, () => true, () => { }).ConfigureAwait(false))!;

    private async Task<PdfDocument?> CopyAsync(PdfPriority priority, Action before, Func<bool> onlyWhen, Action otherwise,
        bool evenIncomplete = false, Action? afterCopy = null)
    {
        MemorySource? memory = null;
        string? file = null;
        try
        {
            await PdfWorker.Shared.RunAsync(priority, () =>
            {
                ThrowIfClosed();
                before();
                if (!onlyWhen()) otherwise();
                else if (_source.Length <= MemoryCopyLimit) WriteTo(memory = new MemorySource(), evenIncomplete);
                else WriteTo(file = TemporaryPath(), evenIncomplete);
                // The worker can start reading another page as soon as this callback returns.
                afterCopy?.Invoke();
            }).ConfigureAwait(false);
            if (memory is null && file is null) return null;
            IByteSource source = memory is not null ? memory : new TemporaryFileSource(file!);
            return await OpenAsync(source, FilePath, _password).ConfigureAwait(false);
        }
        catch
        {
            if (file is not null) TryDelete(file);
            throw;
        }
    }

    private sealed class TemporaryFileSource(string path) : IByteSource
    {
        public string Path => path;
        private readonly ChunkedFileSource _file = new(path, prefetch: false, isLocal: true);
        public long Length => _file.Length;
        public Exception? LastError => _file.LastError;
        public bool Read(long position, Span<byte> target) => _file.Read(position, target);

        public async ValueTask DisposeAsync()
        {
            await _file.DisposeAsync().ConfigureAwait(false);
            TryDelete(path);
        }
    }

    /// <summary>Waits for a file to get its name. What to tell the user when it did, but the old one is still there.</summary>
    internal static async Task<string?> KeptNoteAsync(Task putting)
    {
        try { await putting.ConfigureAwait(false); }
        catch (BackupKeptException e) when (e.IsSaved) { return e.Message; }
        return null;
    }

    /// <param name="expected">What has to be there still. Someone else may have saved it at any moment.</param>
    internal static async Task PutInPlaceAsync(string temp, string path, bool overwrite, FileStamp? expected = null)
    {
        if (expected is { } first) ThrowIfChanged(path, first);
        else if (!File.Exists(path))
        {
            File.Move(temp, path, overwrite: false);
            return;
        }
        if (!overwrite) throw new IOException("檔案已經存在。");
        var backup = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".{Guid.NewGuid():N}.bak");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (attempt > 1 && expected is { } stamp) ThrowIfChanged(path, stamp);
                File.Replace(temp, path, backup, ignoreMetadataErrors: true);
                break;
            }
            catch (Exception e) when (e is IOException and not FileChangedException or UnauthorizedAccessException)
            {
                // Windows can fail halfway, after the original has already been renamed to the backup.
                await RestoreAsync(backup, path).ConfigureAwait(false);
                // A virus scanner or an indexer often holds a new file for a moment.
                if (attempt == 5 || e.HResult is not (SharingViolation or LockViolation)) throw;
                await Task.Delay(100 * attempt).ConfigureAwait(false);
            }
        }
        // Someone can have saved in the moment between the last look and the change. Their file comes back then.
        if (expected is { } before)
        {
            if (await StampOfNewAsync(backup).ConfigureAwait(false) is not { } replaced)
                throw new BackupKeptException($"檔案已經存好，但看不出別人剛才有沒有也存過。之前的版本還留著，叫做「{Path.GetFileName(backup)}」，在同一個資料夾裡。", saved: true);
            if (replaced != before)
            {
                await PutBackAsync(backup, path).ConfigureAwait(false);
                throw new FileChangedException();
            }
        }
        await RemoveBackupAsync(backup).ConfigureAwait(false);
    }

    internal static async Task RemoveBackupAsync(string backup)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (TryDelete(backup)) return;
            if (attempt < 3) await Task.Delay(100 * attempt).ConfigureAwait(false);
        }
        throw new BackupKeptException($"新檔已儲存。舊內容仍保留在同一個資料夾的「{Path.GetFileName(backup)}」，請確認後再處理。", saved: true);
    }

    /// <summary>Puts the file of someone else back in the place of ours.</summary>
    internal static async Task PutBackAsync(string backup, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(backup, path, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5) throw new BackupKeptException($"別人剛才也存了這份檔案，但他的版本放不回去。它現在叫做「{Path.GetFileName(backup)}」，在同一個資料夾裡，內容是完整的。「{Path.GetFileName(path)}」是你的版本。", saved: false, e);
                await Task.Delay(200 * attempt).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Gives the original its name back. When that does not work, the user has to know where it is.</summary>
    internal static async Task RestoreAsync(string backup, string path)
    {
        for (var attempt = 1; !File.Exists(path); attempt++)
        {
            Exception? problem = null;
            // When the server is gone, neither of the two seems to be there.
            if (File.Exists(backup))
            {
                try
                {
                    File.Move(backup, path);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = e; }
            }
            if (attempt == 5) throw new BackupKeptException($"存檔中途失敗。原檔可能暫時叫做「{Path.GetFileName(backup)}」，在同一個資料夾裡，內容是完整的。如果找不到「{Path.GetFileName(path)}」，請把它改回這個名稱。", saved: false, problem);
            await Task.Delay(200 * attempt).ConfigureAwait(false);
        }
    }

    internal static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private void WriteTo(string path, bool evenIncomplete = false)
    {
        if (!evenIncomplete) ThrowIfIncomplete();
        WriteTo(_doc, path);
        if (!evenIncomplete) ThrowIfIncomplete();
    }

    /// <param name="smallerFonts">Not for pages copied from another file: PDFium takes their fonts for new ones and damages some.</param>
    private static void WriteTo(nint doc, string path, bool smallerFonts = true)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        if (!WriteTo(doc, stream, out var error, smallerFonts)) throw new IOException("PDF 寫入失敗。", error);
        stream.Flush(flushToDisk: true);
    }

    private void WriteTo(Stream stream, bool evenIncomplete = false)
    {
        if (!evenIncomplete) ThrowIfIncomplete();
        if (!WriteTo(_doc, stream, out var error)) throw new IOException("PDF 寫入失敗。", error ?? _source.LastError);
        if (!evenIncomplete) ThrowIfIncomplete();
    }

    /// <summary>
    /// A damaged file can list pages that it does not have. Something new in the file can then get the number of such a
    /// page, and PDFium ends the whole program when it goes through all pages and finds something else there. It does
    /// that to make fonts smaller and to write a changed page, so those two steps are left out for such a file.
    /// </summary>
    private static bool EveryPageExists(nint doc)
    {
        var count = Native.FPDF_GetPageCount(doc);
        for (var i = 0; i < count; i++)
            if (Native.FPDF_GetPageSizeByIndexF(doc, i, out _) == 0) return false;
        return true;
    }

    private static unsafe bool WriteTo(nint doc, Stream stream, out Exception? error, bool smallerFonts = true)
    {
        var writer = new WriterState(stream);
        var handle = GCHandle.Alloc(writer);
        try
        {
            var write = new FileWriteStruct { Version = 1, WriteBlock = &WriteBlock, User = GCHandle.ToIntPtr(handle) };
            var flags = Native.SaveNoIncremental | (smallerFonts && EveryPageExists(doc) ? Native.SaveSubsetNewFonts : 0u);
            var ok = Native.FPDF_SaveAsCopy(doc, &write, flags) != 0;
            error = writer.Error;
            return ok && error is null;
        }
        finally
        {
            handle.Free();
        }
    }
}
