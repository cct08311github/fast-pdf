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
        var options = StartOptions.Parse(args);
        using var instance = options.SelfTestFolder is null ? SingleInstance.TryBecomeFirst(options.Files) : null;
        if (instance is null && options.SelfTestFolder is null) return 0;

        if (options.Files.Length > 0)
        {
            var first = PdfDocument.OpenAsync(options.Files[0]);
            _ = first.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            options = options with { FirstDocument = first };
        }
        return AppBuilder.Configure(() => new FastPdfApp(options, instance))
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
    }
}

internal sealed class FastPdfApp(StartOptions options, SingleInstance? instance) : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(options);
            instance?.Listen(window.OpenFromOtherInstance);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
