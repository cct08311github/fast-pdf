using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

public sealed class QpdfArgumentTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("@文字 = --pages ")]
    public void Only_the_stdin_marker_goes_on_the_command_line(string? password)
    {
        const string first = @"C:\files\--one @.pdf", second = @"C:\files\@第二份.pdf", output = @"C:\files\結果.pdf";
        string[] arguments = [first, "--pages", ".", second, second, "--", output];
        var (start, input) = new Qpdf("qpdf.exe").Prepare(arguments, password, CancellationToken.None);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardInput);
        Assert.Empty(start.Arguments);
        Assert.Equal("@-", Assert.Single(start.ArgumentList));
        Assert.Empty(start.StandardInputEncoding!.GetPreamble());
        var prefix = password is null ? "" : $"--password={password}\n";
        Assert.Equal(prefix + string.Join('\n', arguments) + "\n", input);
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\0")]
    [InlineData("\u001a")]
    public async Task Neither_a_path_nor_a_password_can_split_or_truncate_the_list(string separator)
    {
        var tool = new Qpdf("missing.exe");
        var value = $"sample{separator}--pages";
        var badPath = await Assert.ThrowsAsync<PageToolException>(() => tool.RunAsync([@"C:\files\" + value], null));
        Assert.Equal(PageToolError.Failed, badPath.Error);
        var badPassword = await Assert.ThrowsAsync<PageToolException>(() => tool.RunAsync(["--show-npages"], value));
        Assert.Equal(PageToolError.Failed, badPassword.Error);
        Assert.DoesNotContain("sample", badPassword.Message);
    }

    [Fact]
    public async Task Nested_option_files_are_rejected_before_starting_the_tool()
    {
        var error = await Assert.ThrowsAsync<PageToolException>(() => new Qpdf("missing.exe").RunAsync(["@other.args"], null));
        Assert.Equal(PageToolError.Failed, error.Error);
    }

    [Fact]
    public async Task A_cancelled_job_never_starts_the_tool()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new Qpdf("missing.exe").RunAsync(["--show-npages"], null, new CancellationToken(canceled: true)));
    }
}

public sealed class QpdfInputTests : IDisposable
{
    private readonly string _dir;
    private readonly Qpdf _tool;

    public QpdfInputTests()
    {
        var path = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "FASTPDF_TEST_QPDF is not set.");
        _tool = new Qpdf(path!);
        _dir = Directory.CreateTempSubdirectory("fastpdf @ 工具").FullName;
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Source => Path.Combine(AppContext.BaseDirectory, "fixtures", "A.pdf");

    [Fact]
    public async Task A_merge_can_exceed_the_Windows_command_line_limit_and_repeat_paths()
    {
        var input = Path.Combine(_dir, $"-- @中文 {new string('a', 100)}.pdf");
        var output = Path.Combine(_dir, "@合併結果.pdf");
        File.Copy(Source, input);
        var files = Enumerable.Repeat(input, 32768 / input.Length + 2).ToArray();
        var ct = TestContext.Current.CancellationToken;
        await new PageTools(_tool).MergeAsync(files, output, overwrite: false, ct);
        Assert.Equal((files.Length * 3).ToString(), (await _tool.RunAsync(["--show-npages", output], null, ct)).Trim());
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public async Task Passwords_with_spaces_and_unicode_survive_the_pipe_and_stay_out_of_errors()
    {
        var encrypted = Path.Combine(_dir, "@上鎖.pdf");
        const string password = "密碼 @ = 文字 ";
        var ct = TestContext.Current.CancellationToken;
        await _tool.RunAsync(["--encrypt", password, "owner", "256", "--", Source, encrypted], null, ct);
        Assert.Equal("3", (await _tool.RunAsync(["--show-npages", encrypted], password, ct)).Trim());
        var error = await Assert.ThrowsAsync<PageToolException>(() => _tool.RunAsync(["--show-npages", encrypted], "wrong @文字", ct));
        Assert.Equal(PageToolError.Failed, error.Error);
        Assert.DoesNotContain("wrong", error.Message);
    }
}
