using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using FastPdf.App;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

public sealed class ProblemLogTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"FastPdf_Log_{Guid.NewGuid():N}")).FullName;
    private string Current => Path.Combine(_folder, "errors.log");
    private string Previous => Path.Combine(_folder, "errors.previous.log");
    private string Marker => Path.Combine(_folder, "active.session");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_failed_request_read_ends_the_launch_and_only_unexpected_errors_are_logged()
    {
        var log = new ProblemLog(_folder);
        foreach (var error in new Exception[] { new IOException(), new UnauthorizedAccessException(), new Win32Exception(5) })
        {
            Assert.Equal(2, ToolRequests.ReadFailure(error, log.Fatal));
            Assert.False(File.Exists(Current));
        }

        var failure = new InvalidOperationException("sample-request.pdf");
        Assert.Equal(2, ToolRequests.ReadFailure(failure, log.Fatal));
        var line = Assert.Single(File.ReadAllLines(Current));
        Assert.Contains("kind=Fatal stage=Startup type=InvalidOperationException", line);
        Assert.DoesNotContain("sample-request.pdf", line);
    }

    private sealed class PrivateException : Exception
    {
        public override string Message => throw new InvalidOperationException("Message must not be read");
        public override string StackTrace => "private-filename.pdf";
        public override string ToString() => "private-document";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PrivateException ThrowPrivate()
    {
        try { throw new PrivateException(); }
        catch (PrivateException error) { return error; }
    }

    [Fact]
    public void The_record_has_a_time_version_stage_codes_and_frames_but_no_free_text()
    {
        var log = new ProblemLog(_folder);
        var problem = ThrowPrivate();
        problem.Data["field"] = "private-document";
        var inner = new IOException("secret-password\r\nforged-line", problem);
        log.Handled(ProblemStage.Open, new PdfOpenException(OpenError.Format, inner));
        var line = Assert.Single(File.ReadAllLines(Current));
        Assert.True(DateTime.TryParseExact(line.Split(' ')[0], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time));
        Assert.Equal(DateTimeKind.Utc, time.Kind);
        Assert.Contains($"version={typeof(ProblemLog).Assembly.GetName().Version!.ToString(3)}", line);
        Assert.Contains("kind=Handled stage=Open type=PdfOpenException", line);
        Assert.Contains("error=Format", line);
        Assert.Contains($"inner=IOException hr=0x{inner.HResult:X8}", line);
        Assert.Contains("inner=PrivateException", line);
        Assert.Contains(nameof(ThrowPrivate), line);
        Assert.DoesNotContain("private-", line);
        Assert.DoesNotContain("secret-password", line);
        Assert.DoesNotContain("forged-line", line);
        Assert.DoesNotContain(_folder, line);
        Assert.DoesNotContain(".cs:", line);
    }

    [Fact]
    public void A_stack_frame_never_uses_part_of_a_generic_type_or_source_location_as_its_label()
    {
        Assert.Equal("FastPdf.Work.Run", ProblemLog.FrameName("at FastPdf.Work.Run(Int32 argument) in private.cs:line 5"));
        Assert.Equal("FastPdf.Work.Run", ProblemLog.FrameName("於 FastPdf.Work.Run(Int32 argument)"));
        Assert.Equal("FastPdf.Work.Run", ProblemLog.FrameName("在 FastPdf.Work.Run()"));
        Assert.Equal("FastPdf.Work.Run", ProblemLog.FrameName("위치: FastPdf.Work.Run()"));
        Assert.Equal("FastPdf.Work.Run", ProblemLog.FrameName("konum: FastPdf.Work.Run()"));
        Assert.Equal("FastPdf.Work.Run", ProblemLog.FrameName(new string('a', 32) + " FastPdf.Work.Run()"));
        Assert.Null(ProblemLog.FrameName(new string('a', 33) + " FastPdf.Work.Run()"));
        Assert.Null(ProblemLog.FrameName(" FastPdf.Work.Run()"));
        Assert.Null(ProblemLog.FrameName("D: private.pdf(3)"));
        Assert.Null(ProblemLog.FrameName("at:: FastPdf.Work.Run()"));
        Assert.Equal("FastPdf.Work.Run", ProblemLog.FrameName("FastPdf.Work.Run()"));
        Assert.Null(ProblemLog.FrameName("at List<String, Int32>.Add()"));
        Assert.Null(ProblemLog.FrameName("at D:\\private folder\\file.pdf(3)"));
        Assert.Null(ProblemLog.FrameName("D:\\private file.pdf(3)"));
        Assert.Null(ProblemLog.FrameName("at Work.Run in private.cs"));
    }

    [Fact]
    public void Tool_and_system_errors_keep_only_codes()
    {
        var log = new ProblemLog(_folder);
        log.Handled(ProblemStage.Tool, new PageToolException(PageToolError.Failed, @"C:\Users\Private\private-file.pdf"));
        log.Handled(ProblemStage.Save, new Win32Exception(32, "private-value"));
        var lines = File.ReadAllLines(Current);
        Assert.Equal(2, lines.Length);
        Assert.Contains("error=Failed", lines[0]);
        Assert.Contains("win32=32", lines[1]);
        Assert.All(lines, line => Assert.DoesNotContain("private", line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Normal_cancellation_and_password_prompts_are_not_errors()
    {
        var log = new ProblemLog(_folder);
        log.Handled(ProblemStage.Open, new PdfOpenException(OpenError.Password));
        log.Handled(ProblemStage.Render, new TaskCanceledException());
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void A_group_of_cancellations_and_password_prompts_is_quiet_and_cannot_hide_a_real_error()
    {
        var log = new ProblemLog(_folder);
        var expected = new AggregateException(new TaskCanceledException(), new PdfOpenException(OpenError.Password));
        log.Handled(ProblemStage.Background, new AggregateException(expected));
        log.Unobserved(new AggregateException(expected));
        log.Unobserved(new AggregateException(new PdfOpenException(OpenError.Password)));
        log.Unobserved(new AggregateException(Enumerable.Repeat(expected, 1024)));
        Assert.False(File.Exists(Current));
        log.Unobserved(new AggregateException(expected, new AggregateException(new IOException("private-value"))));
        var record = Assert.Single(File.ReadAllLines(Current));
        Assert.Contains("kind=Unobserved stage=Background type=IOException", record);
        Assert.DoesNotContain("private-value", record);
        log.Unobserved(new AggregateException(expected, new AggregateException()));
        Assert.Contains("kind=Unobserved stage=Background type=AggregateException", File.ReadAllLines(Current)[1]);
        log.Fatal(new AggregateException(expected));
        var lines = File.ReadAllLines(Current);
        Assert.Equal(3, lines.Length);
        Assert.Contains("kind=Fatal stage=Startup type=AggregateException", lines[2]);
    }

    [Fact]
    public void Handled_groups_keep_one_real_failure_or_an_empty_group_without_free_text()
    {
        var log = new ProblemLog(_folder);
        var empty = new AggregateException("private-group");
        log.Handled(ProblemStage.Command, empty);
        log.Handled(ProblemStage.Open, new AggregateException(new TaskCanceledException(), empty));
        var cancelled = new AggregateException(new TaskCanceledException());
        for (var i = 0; i < 12; i++) cancelled = new AggregateException(cancelled, cancelled);
        log.Handled(ProblemStage.Background, cancelled);
        log.Handled(ProblemStage.Save, new AggregateException(cancelled, empty,
            new AggregateException(new IOException("private-value"), new InvalidOperationException())));
        var lines = File.ReadAllLines(Current);
        Assert.Equal(3, lines.Length);
        Assert.Contains("kind=Handled stage=Command type=AggregateException", lines[0]);
        Assert.Contains("kind=Handled stage=Open type=AggregateException", lines[1]);
        Assert.Contains("kind=Handled stage=Save type=IOException", lines[2]);
        Assert.All(lines, line => Assert.DoesNotContain("private", line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_fatal_error_is_synchronous_and_not_reported_twice()
    {
        var log = new ProblemLog(_folder);
        var error = new InvalidOperationException("private-value");
        log.Fatal(error);
        Assert.Contains("kind=Fatal stage=Startup", Assert.Single(File.ReadAllLines(Current)));
        log.Fatal(error);
        Assert.Single(File.ReadAllLines(Current));
    }

    [Fact]
    public void Only_an_absolute_local_folder_can_be_used()
    {
        Assert.False(ProblemLog.CanStore("FastPdf"));
        Assert.False(ProblemLog.CanStore(@"\\example.invalid\share\FastPdf"));
        Assert.False(ProblemLog.CanStore(@"\\?\UNC\example.invalid\share\FastPdf"));
        Assert.True(ProblemLog.CanStore(_folder));
    }

    [Fact]
    public void Missing_parent_directories_do_not_prevent_the_first_record()
    {
        var path = Path.Combine(_folder, "new-profile", "local", "FastPdf");
        var log = new ProblemLog(path);
        log.BeginSession();
        try
        {
            Assert.True(File.Exists(Path.Combine(path, "active.session")));
            log.Handled(ProblemStage.Open, new IOException());
            Assert.Contains("kind=Handled stage=Open", Assert.Single(File.ReadAllLines(Path.Combine(path, "errors.log"))));
        }
        finally { log.EndSession(); }
    }

    [Fact]
    public void The_fatal_callback_can_retry_a_failed_write()
    {
        var log = new ProblemLog(_folder);
        var error = new IOException();
        using (var other = new FileStream(Current, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            log.Fatal(error);
            Assert.Equal(0, other.Length);
        }
        log.Fatal(error);
        log.Fatal(error);
        Assert.Contains("kind=Fatal", Assert.Single(File.ReadAllLines(Current)));
    }

    [Fact]
    public void An_interrupted_session_has_a_timestamp_but_normal_and_parallel_sessions_are_quiet()
    {
        var first = new ProblemLog(_folder);
        var second = new ProblemLog(_folder);
        first.BeginSession();
        try
        {
            Assert.True(File.Exists(Marker));
            second.BeginSession();
            second.EndSession();
            Assert.True(File.Exists(Marker));
            Assert.False(File.Exists(Current));
        }
        finally { first.EndSession(); }
        Assert.False(File.Exists(Marker));
        var previous = DateTime.UtcNow.AddMinutes(-3);
        File.WriteAllBytes(Marker, [.. "FastPdf1"u8, .. BitConverter.GetBytes(previous.Ticks)]);
        second.BeginSession();
        try { Assert.Contains($"kind=Interrupted stage=Session previousStart={previous:O}", Assert.Single(File.ReadAllLines(Current))); }
        finally { second.EndSession(); }
        first.BeginSession();
        first.EndSession();
        Assert.False(File.Exists(Marker));
        Assert.Single(File.ReadAllLines(Current));
    }

    [Fact]
    public void A_failed_interruption_report_does_not_overwrite_the_original_start()
    {
        var previous = DateTime.UtcNow.AddMinutes(-5);
        byte[] marker = [.. "FastPdf1"u8, .. BitConverter.GetBytes(previous.Ticks)];
        File.WriteAllBytes(Marker, marker);
        var log = new ProblemLog(_folder);
        using (var occupied = new FileStream(Current, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            log.BeginSession();
            try
            {
                Assert.True(File.Exists(Path.Combine(_folder, "recovery.session")));
                Assert.Equal(marker, File.ReadAllBytes(Marker));
            }
            finally { log.EndSession(); }
        }
        log.BeginSession();
        try { Assert.Contains($"previousStart={previous:O}", Assert.Single(File.ReadAllLines(Current))); }
        finally { log.EndSession(); }
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void The_second_window_has_finished_startup_even_without_the_marker()
    {
        var first = new ProblemLog(_folder);
        first.BeginSession();
        try
        {
            var second = new ProblemLog(_folder);
            second.BeginSession();
            try { second.Fatal(new InvalidOperationException()); }
            finally { second.EndSession(); }
            Assert.Contains("kind=Fatal stage=Ui", Assert.Single(File.ReadAllLines(Current)));
        }
        finally { first.EndSession(); }
    }

    [Fact]
    public void A_damaged_or_unrelated_marker_is_preserved_and_recovery_still_works()
    {
        var recovery = Path.Combine(_folder, "recovery.session");
        var previous = DateTime.UtcNow.AddMinutes(-2);
        byte[][] unexpected = [[], [1, 2, 3], new byte[16], [.. "FastPdf1"u8, .. BitConverter.GetBytes(-1L)]];
        foreach (var bytes in unexpected)
        {
            File.WriteAllBytes(Marker, bytes);
            var log = new ProblemLog(_folder);
            log.BeginSession();
            try { Assert.Equal(16, new FileInfo(recovery).Length); }
            finally { log.EndSession(); }
            Assert.False(File.Exists(recovery));
            Assert.Equal(bytes, File.ReadAllBytes(Marker));
        }
        Assert.False(File.Exists(Current));
        File.WriteAllBytes(recovery, [.. "FastPdf1"u8, .. BitConverter.GetBytes(previous.Ticks)]);
        var next = new ProblemLog(_folder);
        next.BeginSession();
        next.EndSession();
        Assert.False(File.Exists(recovery));
        Assert.Equal(unexpected[^1], File.ReadAllBytes(Marker));
        Assert.Contains($"kind=Interrupted stage=Session previousStart={previous:O}", Assert.Single(File.ReadAllLines(Current)));
    }

    [Fact]
    public void A_clean_session_that_could_not_be_deleted_can_be_reused()
    {
        File.WriteAllBytes(Marker, [.. "FastPdf1"u8, .. BitConverter.GetBytes(0L)]);
        var log = new ProblemLog(_folder);
        log.BeginSession();
        try { Assert.False(File.Exists(Path.Combine(_folder, "recovery.session"))); }
        finally { log.EndSession(); }
        Assert.False(File.Exists(Marker));
        Assert.False(File.Exists(Current));
    }

    [Fact]
    public void Concurrent_writers_rotate_once_and_preserve_each_line()
    {
        File.WriteAllBytes(Current, new byte[ProblemLog.Limit]);
        var writers = Enumerable.Range(0, 4).Select(_ => new ProblemLog(_folder)).ToArray();
        Parallel.ForEach(writers, writer =>
        {
            for (var n = 0; n < 20; n++) writer.Handled(ProblemStage.Batch, new IOException());
        });
        Assert.Equal(ProblemLog.Limit, new FileInfo(Previous).Length);
        var lines = File.ReadAllLines(Current);
        Assert.Equal(80, lines.Length);
        Assert.All(lines, line => Assert.Contains("kind=Handled stage=Batch type=IOException", line));
    }

    [Fact]
    public void The_log_rotates_and_keeps_only_the_previous_file()
    {
        var log = new ProblemLog(_folder);
        File.WriteAllText(Previous, "old");
        File.WriteAllBytes(Current, new byte[ProblemLog.Limit]);
        log.Handled(ProblemStage.Print, new IOException());
        Assert.Equal(ProblemLog.Limit, new FileInfo(Previous).Length);
        Assert.InRange(new FileInfo(Current).Length, 1, ProblemLog.Limit);
        Assert.Contains("stage=Print", Assert.Single(File.ReadAllLines(Current)));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void An_unwritable_location_cannot_hide_the_original_failure()
    {
        var log = new ProblemLog(Current);
        File.WriteAllText(Current, "not a directory");
        log.BeginSession();
        log.Handled(ProblemStage.Command, new IOException());
        log.Fatal(new InvalidOperationException());
        log.EndSession();
        Assert.Equal("not a directory", File.ReadAllText(Current));
    }
}
