using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using FastPdf.Engine;
using Microsoft.Win32.SafeHandles;

namespace FastPdf.App;

internal enum ProblemStage
{
    Startup, Session, Ui, Background, Open, Save, Render, Print, Compare, Batch, Search,
    Attachment, Preview, Tool, Drop, Inbox, Thumbnail, Outline, Command
}

/// <summary>Local diagnostics only. Never pass exception messages, paths, command arguments or document data to the log.</summary>
internal sealed partial class ProblemLog(string folder)
{
    internal const int Limit = 256 * 1024;
    private const int MaxFrames = 12;
    private static ProblemLog? _current;
    private static readonly Lazy<Mutex> Writer = new(() => OperatingSystem.IsWindows()
        ? new Mutex(false, "FastPdf.Errors.v1", new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false })
        : new Mutex());
    private readonly int _mainThread = Environment.CurrentManagedThreadId;
    private FileStream? _session;
    private bool _started;
    private int _fatal;

    [LibraryImport("advapi32")]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int kind, out uint value, uint count, out uint length);

    public static ProblemLog? Install(string? testFolder = null)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // As with the request pipe, never use a UAC-raised process for user diagnostics.
                using var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                const int tokenElevationType = 18;
                if (GetTokenInformation(me.AccessToken, tokenElevationType, out var type, sizeof(uint), out _) == 0 ||
                    type is not (1 or 3)) return null;
            }
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            var path = testFolder ?? Path.Combine(root, "FastPdf");
            if (!CanStore(path)) return null;
            var log = new ProblemLog(path);
            _current = log;
            AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Fatal(e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, e) => log.Unobserved(e.Exception);
            return log;
        }
        catch (Exception) { return null; }
    }

    public static void Report(ProblemStage stage, Exception error) => _current?.Handled(stage, error);
    public static void ReportCode(ProblemStage stage, int code) => _current?.Write("Handled", stage, null, code);

    private static bool Expected(Exception error) =>
        error is OperationCanceledException or PdfOpenException { Error: OpenError.Password };

    // Keep one cause per event. Flatten would discard empty groups, which are not cancellations.
    private static Exception? FirstFailure(Exception error)
    {
        if (error is not AggregateException group) return Expected(error) ? null : error;
        AggregateException? empty = null;
        var groups = new Queue<AggregateException>();
        var queued = new HashSet<AggregateException>(ReferenceEqualityComparer.Instance) { group };
        groups.Enqueue(group);
        while (groups.TryDequeue(out var current))
        {
            if (current.InnerExceptions.Count == 0) empty ??= current;
            foreach (var cause in current.InnerExceptions)
            {
                if (cause is AggregateException nested)
                {
                    // A task failure may be shared by several groups. Queue each group only once.
                    if (queued.Add(nested)) groups.Enqueue(nested);
                }
                else if (!Expected(cause)) return cause;
            }
        }
        return empty;
    }

    internal void Handled(ProblemStage stage, Exception error) => Write("Handled", stage, error);
    internal void Unobserved(AggregateException error) => Write("Unobserved", ProblemStage.Background, error);

    public void Fatal(Exception? error)
    {
        if (Interlocked.Exchange(ref _fatal, 1) != 0) return;
        var stage = Environment.CurrentManagedThreadId != _mainThread ? ProblemStage.Background :
            _started ? ProblemStage.Ui : ProblemStage.Startup;
        // Main may rethrow into the runtime handler. Retry only if the original write failed.
        if (!Write("Fatal", stage, error)) Interlocked.Exchange(ref _fatal, 0);
    }

    internal static bool CanStore(string path) => Path.IsPathFullyQualified(path) && RequestConnections.IsLocal(path);

    private bool PrepareFolder()
    {
        if (!CanStore(folder)) return false;
        if (OperatingSystem.IsWindows())
        {
            // Inspect parents from the drive down, before asking the file system about their children.
            var parents = new Stack<string>();
            for (var parent = Path.GetDirectoryName(folder); parent is not null; parent = Path.GetDirectoryName(parent))
                parents.Push(parent);
            foreach (var parent in parents)
                if (IsLink(parent)) return false;
        }
        return !IsLink(folder) && (Directory.CreateDirectory(folder).Attributes & FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    // Only the window owner holds this file. A locked file means another window is still alive.
    // After a native fault or loss of power there may be no exception handler at all.
    public void BeginSession()
    {
        _started = true;
        try
        {
            if (!PrepareFolder()) return;
            // Preserve an unrecognised or partially written file. Never fall back when a live window has the lock.
            if (!TryBegin("active.session")) TryBegin("recovery.session");
        }
        catch (Exception) { /* A read-only profile must still be able to open a document. */ }
    }

    private bool TryBegin(string name)
    {
        var path = Path.Combine(folder, name);
        if (IsLink(path)) return false;
        var exists = File.Exists(path);
        FileStream? marker = null;
        try
        {
            marker = new FileStream(path, exists ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            ReadOnlySpan<byte> signature = "FastPdf1"u8;
            Span<byte> stamp = stackalloc byte[16];
            if (exists)
            {
                if (marker.Length != stamp.Length) return false;
                marker.ReadExactly(stamp);
                var ticks = BitConverter.ToInt64(stamp[signature.Length..]);
                if (!stamp.StartsWith(signature) || ticks < 0 || ticks > DateTime.MaxValue.Ticks) return false;
                if (ticks > 0 && !Write("Interrupted", ProblemStage.Session, null, previousStart: new DateTime(ticks, DateTimeKind.Utc))) return false;
            }
            signature.CopyTo(stamp);
            BitConverter.TryWriteBytes(stamp[signature.Length..], DateTime.UtcNow.Ticks);
            marker.Position = 0;
            marker.Write(stamp);
            marker.Flush(flushToDisk: true);
            _session = marker;
            marker = null;
            return true;
        }
        finally { try { marker?.Dispose(); } catch (Exception) { } }
    }

    public void EndSession()
    {
        var marker = Interlocked.Exchange(ref _session, null);
        if (marker is null) return;
        try
        {
            // Keep the signature and clear the timestamp while locked. A failed delete leaves a reusable clean marker.
            var path = marker.Name;
            using (marker)
            {
                marker.Position = marker.Length - sizeof(long);
                marker.Write(BitConverter.GetBytes(0L));
                marker.Flush(flushToDisk: true);
            }
            if (CanStore(folder) && !IsLink(folder) && !IsLink(path)) File.Delete(path);
        }
        catch (Exception) { }
    }

    private bool Write(string kind, ProblemStage stage, Exception? error, int? code = null, DateTime? previousStart = null)
    {
        try
        {
            // Never filter a fatal event, even if the terminating exception represents cancellation.
            if (error is not null && kind != "Fatal")
            {
                error = FirstFailure(error);
                if (error is null) return true;
            }
            var version = typeof(ProblemLog).Assembly.GetName().Version?.ToString(4) ?? "unknown";
            var line = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow:O} version={version} kind={kind} stage={stage}"));
            if (previousStart is { } previous) line.Append(" previousStart=").Append(previous.ToString("O", CultureInfo.InvariantCulture));
            if (code is { } value) line.Append(CultureInfo.InvariantCulture, $" code=0x{value:X8}");
            for (var depth = 0; depth < 3 && error is not null; depth++, error = error.InnerException)
            {
                var type = error.GetType().Name;
                line.Append(depth == 0 ? " type=" : " inner=").Append(IsIdentifier(type) ? type : "Exception");
                line.Append(CultureInfo.InvariantCulture, $" hr=0x{error.HResult:X8}");
                if (error is Win32Exception win) line.Append(CultureInfo.InvariantCulture, $" win32={win.NativeErrorCode}");
                if (error is PdfOpenException pdf) line.Append(" error=").Append(pdf.Error);
                if (error is PageToolException tool) line.Append(" error=").Append(tool.Error);
                line.Append(" stack=").Append(Frames(error));
            }
            var bytes = Encoding.UTF8.GetBytes(line.AppendLine().ToString());
            // A second instance can start while the first one is exiting. Serialize the whole rotate-and-append.
            var gate = Writer.Value;
            try { if (!gate.WaitOne(250)) return false; }
            catch (AbandonedMutexException) { /* We now own the mutex after an interrupted writer. */ }
            try
            {
                if (!PrepareFolder()) return false;
                var file = new FileInfo(Path.Combine(folder, "errors.log"));
                if (IsLink(file.FullName)) return false;
                if (file.Exists && file.Length + bytes.Length > Limit)
                {
                    var previousFile = Path.Combine(folder, "errors.previous.log");
                    if (IsLink(previousFile)) return false;
                    File.Move(file.FullName, previousFile, overwrite: true);
                }
                using var output = new FileStream(file.FullName, FileMode.Append, FileAccess.Write, FileShare.Read);
                output.Write(bytes);
                if (kind == "Fatal") output.Flush(flushToDisk: true);
                return true;
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception) { return false; } // Logging must not turn a recoverable error into a crash.
    }

    private static bool IsIdentifier(string name) => name.Length is > 0 and <= 150 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '<' or '>' or '`' or '-');

    // Keep only an unambiguous method label. Never take the last word of a generic type or a path.
    internal static string? FrameName(string text)
    {
        var end = text.IndexOf('(');
        if (end < 1) return null;
        var name = text[..end];
        var start = name.IndexOf(' ') + 1;
        // The runtime prefix may be localized. Only the method name after it can reach the file.
        if (start > 0)
        {
            if (start is < 2 or > 33) return null;
            var prefix = name[..(start - 1)];
            // Allow a localized label ending in a colon, but never a drive letter.
            if (prefix.Length >= 3 && prefix.EndsWith(':')) prefix = prefix[..^1];
            if (!prefix.All(char.IsLetter)) return null;
        }
        name = name[start..];
        return IsIdentifier(name) ? name : null;
    }

    private static string Frames(Exception error)
    {
        try
        {
            var trace = new StackTrace(error, fNeedFileInfo: false);
            var labels = new List<string>();
            for (var i = 0; i < Math.Min(trace.FrameCount, MaxFrames); i++)
            {
                if (trace.GetFrame(i) is not { } frame) continue;
                // Ask the runtime for a frame, never for an exception's free-form StackTrace or ToString().
                var text = new StackTrace(frame).ToString().Trim();
                if (FrameName(text) is { } name)
                    labels.Add(name);
                else if (frame.GetNativeImageBase() is var image && image != 0 &&
                         frame.GetNativeIP() - image is var offset && offset > 0 && offset <= int.MaxValue)
                    labels.Add($"rva+{offset:X}");
            }
            if (labels.Count > 0) return string.Join('|', labels);
        }
        catch (Exception) { /* Optimized native builds may have no method metadata. */ }
        return "-";
    }
}
