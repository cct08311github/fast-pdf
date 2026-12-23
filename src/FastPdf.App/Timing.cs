using System.Diagnostics;
using System.Globalization;

namespace FastPdf.App;

/// <summary>Writes start-up, open and scroll times to a text file. File names are never written.</summary>
internal static class Timing
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Stages = new();
    private static readonly object Gate = new();
    private static double _beforeMain;
    private static long _mainAt;

    public static string LogPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastPdf", "timing.log");

    public static void MarkStart()
    {
        _mainAt = Stopwatch.GetTimestamp();
        using var process = Process.GetCurrentProcess();
        _beforeMain = Math.Max(0, (DateTime.Now - process.StartTime).TotalMilliseconds);
        Stage("main");
    }

    /// <summary>Milliseconds since Windows created this process.</summary>
    public static double SinceProcessStart => _beforeMain + Stopwatch.GetElapsedTime(_mainAt).TotalMilliseconds;

    /// <summary>Notes how far start-up has come. The notes are written with the first page's time.</summary>
    public static void Stage(string name) => Stages.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{name} {SinceProcessStart:F0}"));

    public static string TakeStages()
    {
        var text = string.Join(", ", Stages);
        Stages.Clear();
        return text;
    }

    public static void Log(string text)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
        _ = Task.Run(() =>
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                    File.AppendAllText(LogPath, line);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The log is only a measuring aid; reading PDFs must go on without it.
            }
        });
    }
}
