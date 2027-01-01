using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>The connection to the file is lost, or the user goes on while something is still being written.</summary>
public sealed class InterruptionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Copy(string name)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", name), path);
        return path;
    }

    private static Task Note(PdfDocument doc) => doc.AddNoteAsync(0, (50, 50), "hello", new PdfColor(255, 0, 0), "me");

    /// <summary>A file on a server that stops to answer.</summary>
    private sealed class Server(byte[] data) : IByteSource
    {
        public bool IsGone { get; set; }
        public long Length => data.Length;
        public Exception? LastError { get; private set; }

        public bool Read(long position, Span<byte> target)
        {
            if (position < 0 || position + target.Length > data.Length) return false;
            if (IsGone && position + target.Length > 4096)
            {
                LastError = new IOException("The network name is no longer available.");
                return false;
            }
            data.AsSpan((int)position, target.Length).CopyTo(target);
            return true;
        }

        public ValueTask DisposeAsync() => default;
    }

    [Theory]
    [InlineData("big.pdf")]
    [InlineData("report.pdf")]
    [InlineData("paper.pdf")]
    public async Task A_file_that_was_not_read_completely_is_not_written(string name)
    {
        var server = new Server(File.ReadAllBytes(Copy(name)));
        var doc = await PdfDocument.OpenAsync(server);
        await Note(doc);
        server.IsGone = true;
        var output = Path.Combine(_dir, "out.pdf");
        File.WriteAllText(output, "what was there before");
        await Assert.ThrowsAsync<IncompleteException>(() => doc.SaveAsAsync(output, overwrite: true));
        Assert.Equal("what was there before", File.ReadAllText(output));
        Assert.True(doc.IsIncomplete);
        Assert.True(doc.IsModified);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        // The changes can be kept while the server is still gone.
        await doc.SaveAsAsync(Path.Combine(_dir, "rescued.pdf"), overwrite: false, evenIncomplete: true);
        Assert.False(doc.IsModified);
        await doc.CloseAsync();
        server.IsGone = false;
        doc = await PdfDocument.OpenAsync(server);
        await Note(doc);
        server.IsGone = true;
        await Assert.ThrowsAsync<IncompleteException>(() => doc.SaveAsAsync(output, overwrite: true));

        // PDFium may have kept a part as missing, so this stays when the server is back.
        server.IsGone = false;
        await Assert.ThrowsAsync<IncompleteException>(() => doc.SaveAsAsync(output, overwrite: true));
        await Assert.ThrowsAsync<IncompleteException>(doc.CopyAsync);
        // The user can still keep the changes when they know about it.
        await doc.SaveAsAsync(output, overwrite: true, evenIncomplete: true);
        Assert.False(doc.IsModified);
        Assert.False(doc.IsIncomplete);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_file_that_points_past_its_end_is_damaged_but_not_incomplete()
    {
        const string file = """
            %PDF-1.4
            1 0 obj <</Type/Catalog/Pages 2 0 R>> endobj
            2 0 obj <</Type/Pages/Kids[3 0 R]/Count 1>> endobj
            3 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]/Contents 4 0 R>> endobj
            4 0 obj <</Length 999999>> stream
            0 0 100 100 re f
            endstream endobj
            trailer <</Root 1 0 R/Size 5>>
            startxref
            888888
            %%EOF
            """;
        var doc = await PdfDocument.OpenAsync(new Server(System.Text.Encoding.ASCII.GetBytes(file)));
        await Note(doc);
        await doc.LoadPageSizesAsync();
        Assert.False(doc.IsIncomplete);
        await doc.SaveAsAsync(Path.Combine(_dir, "out.pdf"), overwrite: false);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Changes_count_as_unsaved_until_the_file_is_in_its_place()
    {
        var path = Copy("big.pdf");
        var doc = await PdfDocument.OpenAsync(path);
        await Note(doc);
        var before = new FileInfo(path).Length;
        var save = doc.SaveAsync();
        var early = false;
        while (!save.IsCompleted)
        {
            // In this order, so that a file that gets its place in between does not count.
            var modified = doc.IsModified;
            if (!modified && new FileInfo(path).Length == before) early = true;
        }
        await save;
        Assert.False(early);
        Assert.False(doc.IsModified);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_change_during_a_save_is_still_unsaved_afterwards()
    {
        var path = Copy("big.pdf");
        var doc = await PdfDocument.OpenAsync(path);
        await Note(doc);
        var save = doc.SaveAsync();
        await Task.Delay(50);
        await Note(doc);
        await save;
        Assert.True(doc.IsModified);
        await doc.UndoAsync();
        Assert.False(doc.IsModified);
        // The saved state is given up while a second save of it runs.
        await Note(doc);
        save = doc.SaveAsync();
        await Task.Delay(50);
        await doc.UndoAsync();
        await doc.AddNoteAsync(0, (90, 90), "other", new PdfColor(0, 0, 255), "me");
        await save;
        Assert.True(doc.IsModified);
        await doc.CloseAsync();
    }

    [Fact]
    public void Reading_goes_on_after_the_connection_came_back()
    {
        var path = Copy("big.pdf");
        using var source = new ChunkedFileSource(path, prefetch: false);
        var bytes = File.ReadAllBytes(path);
        var part = new byte[1000];
        Assert.True(source.Read(0, part));
        source.BreakForTest();
        Assert.True(source.Read(3 << 20, part));
        Assert.Equal(bytes.AsSpan(3 << 20, 1000).ToArray(), part);
        source.BreakForTest();
        Assert.True(source.Read(1 << 20, part));
        Assert.Equal(bytes.AsSpan(1 << 20, 1000).ToArray(), part);
    }

    [Fact]
    public void Another_file_with_the_same_name_is_not_mixed_in()
    {
        var path = Copy("big.pdf");
        using var source = new ChunkedFileSource(path, prefetch: false);
        var part = new byte[1000];
        Assert.True(source.Read(0, part));
        source.BreakForTest();
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Assert.False(source.Read(3 << 20, part));
        Assert.NotNull(source.LastError);
    }

    [Fact]
    public async Task A_file_that_was_replaced_is_noticed()
    {
        var path = Copy("report.pdf");
        var doc = await PdfDocument.OpenAsync(path);
        Assert.False(await doc.HasChangedOnDiskAsync());
        await Note(doc);
        await doc.SaveAsync();
        Assert.False(await doc.HasChangedOnDiskAsync());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Assert.True(await doc.HasChangedOnDiskAsync());
        File.Delete(path);
        Assert.False(await doc.HasChangedOnDiskAsync());
        await Note(doc);
        await Assert.ThrowsAsync<FileChangedException>(doc.SaveAsync);
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_note_that_was_undone_together_with_the_version_it_was_in_does_not_block_saving(bool addAnother)
    {
        var qpdf = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(qpdf is null, "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(qpdf!);
        var doc = await PdfDocument.OpenAsync(Copy("A.pdf"));
        await doc.LoadPageSizesAsync();
        await Note(doc);
        await doc.AddNoteAsync(0, (70, 70), "deleted", new PdfColor(255, 0, 0), "me");
        await doc.UndoAsync();
        await doc.PlacePicturesAsync([new PlacedPicture(0, new PageRect(200, 300, 80, 40), new WatermarkImage([.. Enumerable.Repeat((byte)200, 400)], 10, 10))]);
        await Note(doc);
        await doc.UndoAsync();
        await doc.UndoAsync();
        if (addAnother) await doc.AddNoteAsync(0, (300, 300), "IMPORTANT", new PdfColor(255, 255, 0), "me");
        await doc.SaveAsync();
        var saved = await PdfDocument.OpenAsync(doc.FilePath);
        Assert.Equal(addAnother ? 2 : 1, (await saved.GetItemsAsync(0)).Annotations.Count);
        await saved.CloseAsync();
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_file_that_stays_open_is_replaced_and_nothing_is_left_over()
    {
        // Like a file of more than 256 MB, which is never in memory as a whole.
        var path = Copy("big.pdf");
        var doc = await PdfDocument.OpenAsync(path, prefetch: false);
        for (var round = 0; round < 2; round++)
        {
            await Note(doc);
            await doc.SaveAsync();
        }
        await doc.CloseAsync();
        Assert.Equal([path], Directory.GetFiles(_dir, "*", new EnumerationOptions { AttributesToSkip = 0 }));
        var saved = await PdfDocument.OpenAsync(path);
        Assert.Equal(2, (await saved.GetItemsAsync(0)).Annotations.Count);
        await saved.CloseAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_backup_held_after_replacing_the_file_is_reported_without_losing_either_version(bool hold)
    {
        Assert.SkipWhen(hold && !OperatingSystem.IsWindows(), "Windows file sharing is required to block deletion.");
        var path = Path.Combine(_dir, "saved.pdf");
        var temp = Path.Combine(_dir, "new.tmp");
        var backup = Path.Combine(_dir, ".saved.bak");
        File.WriteAllText(path, "original");
        File.WriteAllText(temp, "replacement");
        File.Replace(temp, path, backup, ignoreMetadataErrors: true);
        if (hold)
        {
            using var reader = File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.Read);
            var note = await PdfDocument.KeptNoteAsync(PdfDocument.RemoveBackupAsync(backup));
            Assert.Contains("新檔已儲存", note);
            Assert.Contains(".saved.bak", note);
            Assert.Equal("original", File.ReadAllText(backup));
            Assert.Equal("replacement", File.ReadAllText(path));
        }
        Assert.Null(await PdfDocument.KeptNoteAsync(PdfDocument.RemoveBackupAsync(backup)));
        Assert.False(File.Exists(backup));
        Assert.Equal("replacement", File.ReadAllText(path));
    }

    [Fact]
    public async Task An_original_that_lost_its_name_gets_it_back()
    {
        var (backup, path) = (Path.Combine(_dir, ".x.bak"), Path.Combine(_dir, "a.pdf"));
        File.WriteAllText(backup, "original");
        await PdfDocument.RestoreAsync(backup, path);
        Assert.Equal("original", File.ReadAllText(path));
        var error = await Assert.ThrowsAsync<BackupKeptException>(() => PdfDocument.RestoreAsync(backup, Path.Combine(_dir, "b.pdf")));
        Assert.Contains(".x.bak", error.Message);
        Assert.False(error.IsSaved);
        // A file that is there is never replaced.
        File.WriteAllText(backup, "older");
        await PdfDocument.RestoreAsync(backup, path);
        Assert.Equal("original", File.ReadAllText(path));
    }

    [Fact]
    public async Task The_version_of_someone_else_comes_back_or_the_user_hears_where_it_is()
    {
        var (backup, path) = (Path.Combine(_dir, ".y.bak"), Path.Combine(_dir, "a.pdf"));
        File.WriteAllText(backup, "theirs");
        File.WriteAllText(path, "ours");
        await PdfDocument.PutBackAsync(backup, path);
        Assert.Equal("theirs", File.ReadAllText(path));
        // Nothing can be moved to the place of a folder.
        File.WriteAllText(backup, "theirs");
        var error = await Assert.ThrowsAsync<BackupKeptException>(() => PdfDocument.PutBackAsync(backup, _dir));
        Assert.Contains(".y.bak", error.Message);
        Assert.False(error.IsSaved);
        Assert.Equal("theirs", File.ReadAllText(backup));
    }

    [Fact]
    public async Task Overlays_do_not_move_the_page_or_ignore_the_trim_box()
    {
        var qpdf = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(qpdf is null, "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(qpdf!);
        foreach (var angle in new[] { 0, 90 })
        foreach (var boxes in new[] { "/TrimBox[40 60 220 420]", "/CropBox[10 20 270 460]", "/CropBox[10 20 270 460]/TrimBox[40 60 220 420]" })
        {
            var file = "%PDF-1.7\n1 0 obj <</Type/Catalog/Pages 2 0 R>> endobj\n2 0 obj <</Type/Pages/Kids[3 0 R]/Count 1>> endobj\n" +
                $"3 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 300 500]/Rotate {angle}{boxes}/Resources<<>>>> endobj\ntrailer <</Root 1 0 R/Size 4>>\n%%EOF\n";
            var doc = await PdfDocument.OpenAsync(new Server(System.Text.Encoding.ASCII.GetBytes(file)));
            try
            {
                await Assert.ThrowsAsync<ContentChangeException>(() => doc.AddWatermarkAsync(_ => [], [0], false));
                await Assert.ThrowsAsync<ContentChangeException>(() => doc.AddReadTextAsync([(0, [])]));
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => doc.AddWatermarkAsync(
                    _ => [new WatermarkMark([], null, 0, 0, 0, 20, default, double.NaN)], [0], false));
            }
            finally { await doc.CloseAsync(); }
        }
    }

    private static Task<PdfDocument> AlternatingCrops(int count = 4)
    {
        var file = new System.Text.StringBuilder("%PDF-1.7\n1 0 obj <</Type/Catalog/Pages 2 0 R>> endobj\n");
        file.Append($"2 0 obj <</Type/Pages/Kids[{string.Join(" ", Enumerable.Range(3, count).Select(n => $"{n} 0 R"))}]/Count {count}>> endobj\n");
        for (var i = 0; i < count; i++)
        {
            var crop = (i % 4) switch { 0 => "/TrimBox[10 10 190 240]", 2 => "/CropBox[10 20 180 215]", _ => "" };
            file.Append($"{i + 3} 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 200 250]{crop}/Resources<<>>>> endobj\n");
        }
        file.Append($"trailer <</Root 1 0 R/Size {count + 3}>>\n%%EOF\n");
        return PdfDocument.OpenAsync(new Server(System.Text.Encoding.ASCII.GetBytes(file.ToString())));
    }

    [Fact]
    public async Task Reading_lists_every_unsupported_page_before_it_starts()
    {
        var doc = await AlternatingCrops(34);
        try
        {
            var pages = Enumerable.Range(0, 34).Reverse().Append(0).ToArray();
            var before = await doc.GetRevisionAsync();
            var error = await Assert.ThrowsAsync<ContentChangeException>(() => doc.CheckReadTextPagesAsync(pages));
            Assert.Contains("第 1、3、5、7、9、11、13、15、17、19、21、23、25、27、29、31、33 頁", error.Message);
            var refused = await Assert.ThrowsAsync<ContentChangeException>(() => FastPdf.Ocr.DocumentReader.ReadAsync(doc, pages));
            Assert.Equal(error.Message, refused.Message);
            await doc.CheckReadTextPagesAsync([33, 1, 17]);
            Assert.Equal(before, await doc.GetRevisionAsync());
            Assert.False(doc.IsModified);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task Skipping_cropped_pages_needs_confirmation_and_keeps_the_remaining_order()
    {
        var doc = await AlternatingCrops();
        try
        {
            var before = await doc.GetRevisionAsync();
            var calls = 0;
            Task<bool> Allow(IReadOnlyList<int> refused, int remaining)
            {
                calls++;
                Assert.Equal([0, 2], refused);
                Assert.Equal(2, remaining);
                return Task.FromResult(true);
            }
            var selected = await FastPdf.Ocr.DocumentReader.SelectPagesAsync(doc, [3, 2, 0, 1], before, Allow, default);
            Assert.Equal([3, 1], selected);
            Assert.Equal([1, 3], await FastPdf.Ocr.DocumentReader.SelectPagesAsync(doc, [1, 3], before, Allow, default));
            Assert.Equal(1, calls);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FastPdf.Ocr.DocumentReader.ReadAsync(doc, [0, 1], null,
                (refused, remaining) => { Assert.Equal([0], refused); Assert.Equal(1, remaining); return Task.FromResult(false); }, default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FastPdf.Ocr.DocumentReader.ReadAsync(doc, [0, 2], null,
                (refused, remaining) => { Assert.Equal([0, 2], refused); Assert.Equal(0, remaining); return Task.FromResult(true); }, default));
            using var stop = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FastPdf.Ocr.DocumentReader.ReadAsync(doc, [0, 3], null,
                (_, _) => { stop.Cancel(); return Task.FromResult(true); }, stop.Token));
            Assert.Equal(before, await doc.GetRevisionAsync());
            Assert.False(doc.IsModified);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task Only_confirmed_readable_pages_reach_the_recognizer()
    {
        FastPdf.Ocr.PageReader.Folder = Environment.GetEnvironmentVariable("FASTPDF_TEST_OCR");
        Assert.SkipWhen(string.IsNullOrEmpty(FastPdf.Ocr.PageReader.Folder), "FASTPDF_TEST_OCR is not set.");
        var doc = await AlternatingCrops();
        try
        {
            var result = await FastPdf.Ocr.DocumentReader.ReadAsync(doc, [2, 3, 0, 1], null, (refused, remaining) =>
            {
                Assert.Equal([0, 2], refused);
                Assert.Equal(2, remaining);
                return Task.FromResult(true);
            }, default);
            Assert.Equal([3, 1], result.NothingFound);
            Assert.Equal(0, result.PagesRead);
            Assert.False(doc.IsModified);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task A_change_during_the_crop_question_aborts_the_original_read()
    {
        var doc = await AlternatingCrops();
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => FastPdf.Ocr.DocumentReader.ReadAsync(doc, [2, 3], null,
                async (_, _) => { await Note(doc); return true; }, default));
            Assert.Contains("文件又有其他修改", error.Message);
            Assert.Single((await doc.GetItemsAsync(0)).Annotations);
            Assert.True(doc.IsModified);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task Pages_with_a_unit_of_their_own_are_refused_instead_of_marked_in_the_wrong_place()
    {
        var qpdf = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(qpdf is null, "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(qpdf!);
        foreach (var (unit, turn) in new[] { (1, 0), (1, 90), (2, 0), (2, 90) })
        {
            var file = $"%PDF-1.7\n1 0 obj <</Type/Catalog/Pages 2 0 R>> endobj\n2 0 obj <</Type/Pages/Kids[3 0 R]/Count 1>> endobj\n" +
                $"3 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 300 500]/Rotate {turn}/UserUnit {unit}/Resources<<>>>> endobj\ntrailer <</Root 1 0 R/Size 4>>\n%%EOF\n";
            var doc = await PdfDocument.OpenAsync(new Server(System.Text.Encoding.ASCII.GetBytes(file)));
            var picture = new WatermarkImage([.. Enumerable.Repeat((byte)200, 400)], 10, 10);
            Task Mark() => doc.AddWatermarkAsync(_ => [new WatermarkMark([], picture, 10, 30, 0, 20, new PdfColor(0, 0, 0), 1)], [0], false);
            if (unit == 1) await Mark();
            else
            {
                await Assert.ThrowsAsync<ContentChangeException>(Mark);
                await Assert.ThrowsAsync<ContentChangeException>(() => FastPdf.Ocr.DocumentReader.ReadAsync(doc, [0], null,
                    (_, _) => throw new InvalidOperationException("A page cannot opt out of a document-wide check."), default));
                Assert.False(doc.IsModified);
            }
            await doc.CloseAsync();
        }
    }
}
