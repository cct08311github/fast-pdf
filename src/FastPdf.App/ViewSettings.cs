using System.Globalization;

namespace FastPdf.App;

/// <summary>Window size from last time. It also tells how wide to draw the first page before the window exists.</summary>
internal sealed record ViewSettings(double WindowWidth, double WindowHeight, bool Maximized, double ViewWidth, double Scaling)
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastPdf", "view.txt");

    public static ViewSettings? Load()
    {
        try
        {
            var v = File.ReadAllText(FilePath).Split(' ').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            var valid = v is [>= 480 and <= 20000, >= 320 and <= 20000, 0 or 1, >= 100 and <= 20000, >= 0.5 and <= 8];
            return valid ? new ViewSettings(v[0], v[1], v[2] == 1, v[3], v[4]) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, string.Create(CultureInfo.InvariantCulture,
                $"{WindowWidth} {WindowHeight} {(Maximized ? 1 : 0)} {ViewWidth} {Scaling}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Losing the window size is not worth a message.
        }
    }
}
