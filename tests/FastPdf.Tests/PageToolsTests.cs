using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

public sealed class PageRangeTests
{
    [Theory]
    [InlineData("1-3,5", "1-3 5")]
    [InlineData(" １－３、５；8- ", "1-3 5 8-10")]
    [InlineData("-2", "1-2")]
    [InlineData("3，1", "3 1")]
    [InlineData("10", "10")]
    [InlineData("0", null)]
    [InlineData("11", null)]
    [InlineData("3-1", null)]
    [InlineData("1-2-3", null)]
    [InlineData("-", null)]
    [InlineData("a", null)]
    [InlineData("", null)]
    [InlineData("99999999999", null)]
    public void Page_lists_are_read(string text, string? expected)
    {
        var ranges = PageRanges.Parse(text, 10);
        Assert.Equal(expected, ranges is null ? null : string.Join(' ', ranges));
    }

    [Theory]
    [InlineData("1 3")]
    [InlineData("１　３")]
    [InlineData("1\t3")]
    [InlineData("1\r\n3")]
    [InlineData("2,1-1 3")]
    [InlineData("1 3-18")]
    [InlineData("1\u00AD3")]
    [InlineData("1\u00023")]
    [InlineData("1\uFEFF3")]
    public void Separate_numbers_cannot_turn_into_another_page(string text) =>
        Assert.Null(PageRanges.Parse(text, 20));

    [Theory]
    [InlineData(0)]
    [InlineData(0xFFFE)]
    [InlineData(0x200B)]
    [InlineData(0x200C)]
    [InlineData(0x200D)]
    [InlineData(0x2060)]
    public void Invisible_markers_are_not_part_of_a_page_number(int code)
    {
        Assert.Null(PageRanges.Parse($"1{(char)code}3", 20));
        Assert.Null(PageRanges.Parse($"13{(char)code}", 20));
    }

    [Theory]
    [InlineData(" - ")]
    [InlineData("1, - , 3")]
    [InlineData("1²")]
    [InlineData("1①")]
    public void An_empty_range_or_a_decoration_is_not_a_page_number(string text) =>
        Assert.Null(PageRanges.Parse(text, 20));

    [Theory]
    [InlineData("13", "13")]
    [InlineData("- 2", "1-2")]
    [InlineData("１﹣２﹐３､５", "1-2 3 5")]
    [InlineData("  1 - 3,  5 ;  8 - ", "1-3 5 8-20")]
    [InlineData("－２、５；８ ～ １０，１２ -", "1-2 5 8-10 12-20")]
    [InlineData("\t1 \n– 3 ,  5 — 7", "1-3 5-7")]
    public void Spaces_around_separators_are_allowed(string text, string expected) =>
        Assert.Equal(expected, string.Join(' ', PageRanges.Parse(text, 20)!));

    [Fact]
    public void Neighbouring_pages_are_joined() =>
        Assert.Equal("5 1-3 3 2 9-10", string.Join(' ', PageRanges.Join([5, 1, 2, 3, 3, 2, 9, 10])));
}

public sealed class MergeInputTests
{
    [Fact]
    public async Task Cancelling_at_the_final_confirmation_stops_before_checking_an_existing_output()
    {
        var inputs = new[] { "A.pdf", "B.pdf" }.Select(name => Path.Combine(AppContext.BaseDirectory, "fixtures", name)).ToArray();
        var output = Path.GetTempFileName();
        using var stop = new CancellationTokenSource();
        Task Confirm(string[] paths)
        {
            if (paths.Length == inputs.Length) stop.Cancel();
            return Task.CompletedTask;
        }
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new PageTools("missing.exe").MergeAsync(inputs, output, false, stop.Token, Confirm));
            Assert.True(stop.IsCancellationRequested);
            Assert.Equal(0, new FileInfo(output).Length);
        }
        finally { File.Delete(output); }
    }

    [Fact]
    public async Task Cancelling_during_confirmation_stops_before_the_first_read()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var output = Path.Combine(folder, "out.pdf");
        using var stop = new CancellationTokenSource();
        Task Confirm(string[] paths)
        {
            stop.Cancel();
            return Task.CompletedTask;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PageTools("missing.exe").MergeAsync(
            [Path.Combine(folder, "first.pdf"), Path.Combine(folder, "second.pdf")], output, false, stop.Token, Confirm));
        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Permission_is_checked_at_each_open_and_before_the_page_tool_reopens_files(int stopAt)
    {
        var inputs = new[] { "A.pdf", "B.pdf" }.Select(name => Path.Combine(AppContext.BaseDirectory, "fixtures", name)).ToArray();
        var output = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
        var calls = new List<string[]>();
        Task Check(string[] paths)
        {
            calls.Add(paths);
            if (calls.Count == stopAt) throw new OperationCanceledException();
            return Task.CompletedTask;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PageTools("missing.exe").MergeAsync(inputs, output, false, TestContext.Current.CancellationToken, Check));
        Assert.Equal(stopAt, calls.Count);
        Assert.Equal([inputs[0]], calls[0]);
        if (stopAt >= 2) Assert.Equal([inputs[1]], calls[1]);
        if (stopAt == 3) Assert.Equal(inputs, calls[2]);
        Assert.False(File.Exists(output));
    }
}

/// <summary>These need qpdf: set FASTPDF_TEST_QPDF to its full path.</summary>
public sealed class PageToolsTests : IDisposable
{
    private readonly string _dir;
    private readonly PageTools _tools;

    public PageToolsTests()
    {
        var path = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "FASTPDF_TEST_QPDF is not set.");
        _tools = new PageTools(path!);
        _dir = Directory.CreateTempSubdirectory("fastpdf 工具").FullName;
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string Copy(string name, string? newName = null)
    {
        var path = Path.Combine(_dir, newName ?? name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", name), path);
        return path;
    }

    [Fact]
    public async Task A_missing_tool_is_reported_and_leaves_nothing_behind()
    {
        var tools = new PageTools(Path.Combine(_dir, "none.exe"));
        var output = Path.Combine(_dir, "out.pdf");
        var problem = await Assert.ThrowsAsync<PageToolException>(() => tools.MergeAsync([Copy("A.pdf"), Copy("B.pdf")], output, overwrite: false, TestContext.Current.CancellationToken));
        Assert.Equal(PageToolError.NotStarted, problem.Error);
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public async Task Files_are_merged_in_order_and_keep_the_first_contents_and_annotations()
    {
        var first = Copy("features.pdf", "--first, 1.pdf");
        var second = Copy("A.pdf", "@二.pdf");
        var output = Path.Combine(_dir, "合併.pdf");
        var one = await PdfDocument.OpenAsync(first);
        await one.AddNoteAsync(0, (10, 10), "留下", new PdfColor(255, 0, 0), "a");
        await one.SaveAsync();
        await one.CloseAsync();
        var two = await PdfDocument.OpenAsync(second);
        var expected = two.PageCount + 3;
        await two.CloseAsync();

        await _tools.MergeAsync([first, second], output, overwrite: false);
        var merged = await PdfDocument.OpenAsync(output);
        Assert.Equal(expected, merged.PageCount);
        Assert.Equal(3, (await merged.GetOutlineAsync()).Count);
        Assert.Contains((await merged.GetItemsAsync(0)).Annotations, a => a.Contents == "留下");
        Assert.True(merged.HasForm);
        await merged.CloseAsync();
        await Assert.ThrowsAsync<PageToolException>(() => _tools.MergeAsync([first, second], output, overwrite: false));
        await Assert.ThrowsAsync<PageToolException>(() => _tools.MergeAsync([first, second], second, overwrite: true));
        await _tools.MergeAsync([second, first], output, overwrite: true);
        Assert.Equal(3, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public async Task Encrypted_files_are_not_merged()
    {
        await Assert.ThrowsAsync<PageToolException>(() => _tools.MergeAsync([Copy("A.pdf"), Copy("locked.pdf")], Path.Combine(_dir, "x.pdf"), false));
        await Assert.ThrowsAsync<PdfOpenException>(() => _tools.MergeAsync([Copy("B.pdf"), Copy("E_enc_user.pdf")], Path.Combine(_dir, "x.pdf"), false));
        Assert.False(File.Exists(Path.Combine(_dir, "x.pdf")));
    }

    [Fact]
    public async Task Pages_can_be_reordered_and_left_out()
    {
        var doc = await PdfDocument.OpenAsync(Copy("features.pdf"));
        var output = Path.Combine(_dir, "new.pdf");
        await _tools.ExtractAsync(doc, [3, 1], output, overwrite: false);
        var result = await PdfDocument.OpenAsync(output);
        Assert.Equal(2, result.PageCount);
        Assert.False((await result.SearchPageAsync(0, "x")).HasText);
        Assert.Single((await result.SearchPageAsync(1, "風險管理")).Hits);
        await result.CloseAsync();
        await Assert.ThrowsAsync<PageToolException>(() => _tools.ExtractAsync(doc, [1], doc.FilePath, overwrite: true));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_file_is_split_into_parts_or_not_at_all()
    {
        var doc = await PdfDocument.OpenAsync(Copy("big.pdf"));
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;
        var files = await _tools.SplitAsync(doc, [new(1, 100), new(101, 300)], folder);
        Assert.Equal(["big-1（1-100）.pdf", "big-2（101-300）.pdf"], files.Select(Path.GetFileName));
        var part = await PdfDocument.OpenAsync(files[1]);
        Assert.Equal(200, part.PageCount);
        await part.CloseAsync();
        Assert.True(new FileInfo(files[0]).Length < new FileInfo(doc.FilePath).Length * 0.8);

        File.Delete(files[0]);
        await Assert.ThrowsAsync<PageToolException>(() => _tools.SplitAsync(doc, [new(1, 100), new(101, 300)], folder));
        Assert.Single(Directory.GetFiles(folder));
        using var stop = new CancellationTokenSource();
        var progress = new Stopper(stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _tools.SplitAsync(doc, [new(1, 2), new(3, 4), new(5, 6)], folder, progress, stop.Token));
        Assert.Single(Directory.GetFiles(folder));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _tools.SplitAsync(doc, [new(1, 2), new(3, 4)], folder, new FailedProgress()));
        Assert.Equal(files[1], Assert.Single(Directory.GetFiles(folder)));
        await doc.CloseAsync();
    }

    private sealed class FailedProgress : IProgress<int>
    {
        public void Report(int value) => throw new InvalidOperationException();
    }

    private sealed class Stopper(CancellationTokenSource stop) : IProgress<int>
    {
        public void Report(int value) => stop.Cancel();
    }

    [Fact]
    public async Task Encrypted_file_stays_encrypted_when_split()
    {
        var path = Copy("E_enc_user.pdf");
        var doc = await PdfDocument.OpenAsync(path, "usr");
        var output = Path.Combine(_dir, "new.pdf");
        await _tools.ExtractAsync(doc, [1], output, overwrite: false);
        await doc.CloseAsync();
        await Assert.ThrowsAsync<PdfOpenException>(() => PdfDocument.OpenAsync(output));
        var locked = await PdfDocument.OpenAsync(Copy("locked.pdf"));
        await Assert.ThrowsAsync<PageToolException>(() => _tools.ExtractAsync(locked, [1], Path.Combine(_dir, "no.pdf"), overwrite: false));
        await locked.CloseAsync();
    }
}
