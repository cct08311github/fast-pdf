using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>What the command line asked for.</summary>
internal sealed record StartOptions(string[] Files, string? SelfTestFolder)
{
    /// <summary>The first file starts loading before the window exists, to save time.</summary>
    public Task<PdfDocument>? FirstDocument { get; init; }
    public Task<EarlyPage?>? FirstPage { get; init; }
    public ViewSettings? Settings { get; init; }

    public static StartOptions Parse(string[] args)
    {
        var selfTest = args.Length >= 2 && args[0] == "--selftest" ? Path.GetFullPath(args[1]) : null;
        var files = (selfTest is null ? args : args[2..]).Select(Path.GetFullPath).ToArray();
        return new StartOptions(files, selfTest);
    }
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Timing.MarkStart();
        var refused = OperatingSystem.IsWindows() ? ProcessHardening.Apply() : [];
        var options = StartOptions.Parse(args);
        using var instance = options.SelfTestFolder is null ? SingleInstance.TryBecomeFirst(options.Files) : null;
        if (instance is null && options.SelfTestFolder is null) return 0;

        if (refused.Count > 0) Timing.Log($"protections refused by Windows: {string.Join(", ", refused)}");
        options = options with { Settings = ViewSettings.Load() };
        if (options.Files.Length > 0)
        {
            var (document, page) = EarlyPage.Start(options.Files[0], options.Settings);
            options = options with { FirstDocument = document, FirstPage = page };
        }
        return AppBuilder.Configure(() => new FastPdfApp(options, instance))
            .UsePlatformDetect()
            .With(WindowsDrawing())
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
    }

    /// <summary>
    /// How the window reaches the screen. FASTPDF_DRAWING exists to compare the ways on one computer:
    /// "software" uses no graphics card, "simple" uses it without the Windows composition engine.
    /// </summary>
    private static Win32PlatformOptions WindowsDrawing() => Environment.GetEnvironmentVariable("FASTPDF_DRAWING") switch
    {
        "software" => new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] },
        "simple" => new Win32PlatformOptions { CompositionMode = [Win32CompositionMode.RedirectionSurface] },
        _ => new Win32PlatformOptions(),
    };
}

internal sealed class FastPdfApp(StartOptions options, SingleInstance? instance) : Application
{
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
            var window = new MainWindow(options);
            instance?.Listen(window.OpenFromOtherInstance);
            desktop.MainWindow = window;
            Timing.Stage("window built");
        }
        base.OnFrameworkInitializationCompleted();
    }
}
