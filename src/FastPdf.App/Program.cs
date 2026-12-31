using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Fast.Protocol;

namespace FastPdf.App;

/// <summary>What the command line asked for.</summary>
internal sealed record StartOptions(string[] Files, string? SelfTestFolder)
{
    /// <summary>The first file starts loading before the window exists, to save time.</summary>
    public EarlyLoad? Preload { get; set; }
    public ViewSettings? Settings { get; init; }

    /// <summary>The document to show first.</summary>
    public string? StartFile { get; init; }

    public static StartOptions Parse(string[] args)
    {
        var selfTest = args.Length >= 2 && args[0] == "--selftest" ? Path.GetFullPath(args[1]) : null;
        var files = (selfTest is null ? args : args[2..]).Select(Path.GetFullPath).ToArray();
        return new StartOptions(files, selfTest);
    }
}

internal static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--capabilities" or "--request", _, ..]) return 2;
        var requested = args is ["--request"];
        if (!requested) Timing.MarkStart();
        // Kernel32 only. Protect the process without touching the standard handles or loading a private C runtime.
        var refused = OperatingSystem.IsWindows() ? ProcessHardening.Apply() : [];
        StandardRequest? input = null;
        if (requested)
        {
            if (!OperatingSystem.IsWindows()) return 2;
            // Read must be the first use of the standard handles, before timing, logging and UI libraries.
            try
            {
                var (request, exit) = StandardRequest.Read(FastProgram.FastPdf, ToolRequests.Offers);
                if (request is null) return exit;
                input = request;
            }
            catch (Exception e)
            {
                return ToolRequests.ReadFailure(e, static error => ProblemLog.Install()?.Fatal(error));
            }
            Timing.MarkStart();
        }

        if (OperatingSystem.IsWindows() && PreviewPane.RunCommand(args) is { } result) return result;
        // The elevated preview commands must never write to a user folder. A self-test has its own results.
        var log = args is ["--selftest", _, ..] ? null : ProblemLog.Install();
        try { return Run(args, refused, log, input); }
        catch (Exception e)
        {
            log?.Fatal(e);
            throw;
        }
    }

    private static int Run(string[] args, IReadOnlyList<string> refused, ProblemLog? log, StandardRequest? input)
    {
        if (args is ["--capabilities"])
        {
            using var output = Console.OpenStandardOutput();
            output.Write(System.Text.Encoding.UTF8.GetBytes(ToolRequests.Capabilities()));
            return 0;
        }
        var requested = input is not null;
        var options = requested ? new StartOptions([], null) : StartOptions.Parse(args);
        if (options.SelfTestFolder is { } resultsFolder)
        {
            try
            {
                Directory.CreateDirectory(resultsFolder);
                if (Directory.EnumerateFileSystemEntries(resultsFolder).Any()) return 2;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 2; }
        }
        using var instance = options.SelfTestFolder is null && OperatingSystem.IsWindows() ? new SingleInstance() : null;
        if (OperatingSystem.IsWindows() && instance?.Start(options.Files, input) is { } exit) return exit;

        log?.BeginSession();
        if (refused.Count > 0) Timing.Log($"protections refused by Windows: {string.Join(", ", refused)}");
        var state = options.SelfTestFolder is null ? AppState.Load(alone: instance?.IsSecondWindow == true) : new AppState();
        // Exclude a requested startup file from the check for missing tabs just like a double-clicked file.
        if (instance?.FirstLocalFile is { } initial) options = options with { Files = [initial] };
        var start = options.Files.FirstOrDefault() ?? (requested ? null : state.StartTab);
        options = options with { Settings = ViewSettings.Load(), StartFile = start };
        if (start is { } file && RequestConnections.IsLocalFile(file))
            options.Preload = EarlyPage.Start(file, options.Settings, state.Find(file));
        var code = AppBuilder.Configure(() => new FastPdfApp(options, state, instance))
            .UsePlatformDetect()
            .With(WindowsDrawing())
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
        log?.EndSession();
        return code;
    }

    /// <summary>
    /// How the window reaches the screen. Drawing without the graphics card starts faster and scrolls at least as
    /// smoothly on ordinary screens, because pages are finished pictures; very large screens need the card.
    /// FASTPDF_DRAWING ("software" or "graphics") overrides the choice, to compare both on one computer.
    /// </summary>
    private static Win32PlatformOptions WindowsDrawing()
    {
        const long largeScreen = 5_000_000;
        var software = Environment.GetEnvironmentVariable("FASTPDF_DRAWING") switch
        {
            "software" => true,
            "graphics" => false,
            _ => OperatingSystem.IsWindows() && (long)GetSystemMetrics(0) * GetSystemMetrics(1) < largeScreen,
        };
        return software
            ? new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] }
            : new Win32PlatformOptions { CompositionMode = [Win32CompositionMode.RedirectionSurface] };
    }

    /// <summary>Index 0 is the main screen's width and 1 its height, in real pixels.</summary>
    [LibraryImport("user32")]
    private static partial int GetSystemMetrics(int index);
}

internal sealed class FastPdfApp(StartOptions options, AppState state, SingleInstance? instance) : Application
{
    private bool _isTelling;
    private long _quietUntil;

    /// <summary>The last resort. Without it one forgotten case would end the program, with the changes in every tab.</summary>
    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        ProblemLog.Report(ProblemStage.Ui, e.Exception);
        if (_isTelling || Environment.TickCount64 < _quietUntil || ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } window }) return;
        _ = TellAsync(window, e.Exception);
    }

    private async Task TellAsync(Window window, Exception problem)
    {
        _isTelling = true;
        try { await Dialogs.ShowAsync(window, "發生沒有預期的問題", $"剛才的動作可能沒有完成。\n{Problems.Explain(problem)}\n\n請先用「另存新檔」保留還沒儲存的修改，再關閉並重新開啟 FastPdf。"); }
        finally
        {
            // A problem that comes again with every drawing must leave time to save.
            (_isTelling, _quietUntil) = (false, Environment.TickCount64 + 30_000);
        }
    }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Timing.Stage("platform");
        Styles.Add(new FluentTheme());
        Styles.AddRange(Look.Styles());
        Timing.Stage("theme");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(options, state);
            if (instance is not null)
            {
                window.Opened += (_, _) => _ = window.ReceiveAsync(instance.Requests);
                window.Closed += (_, _) => instance.Requests.Stop();
            }
            desktop.MainWindow = window;
            Timing.Stage("window built");
        }
        if (options.SelfTestFolder is null) Dispatcher.UIThread.UnhandledException += OnUnhandled;
        base.OnFrameworkInitializationCompleted();
    }
}
