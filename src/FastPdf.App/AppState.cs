using System.Globalization;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>
/// What the program remembers between runs: open tabs, where each document was left, marker colors and the name
/// that goes on annotations. One line per fact, with values separated by tabs.
/// </summary>
internal sealed class AppState
{
    private const int MaxSeen = 300;
    public const int MaxTabs = 100;
    /// <summary>Where the program keeps what it remembers.</summary>
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastPdf");
    private static readonly string FilePath = Path.Combine(Folder, "state.txt");

    /// <summary>Where documents were left, the most recent one last.</summary>
    private readonly List<(string Path, ViewState State)> _seen = [];

    /// <summary>Where this state is saved. Null when it must not be.</summary>
    private string? _file = FilePath;
    public bool CanSave => _file is not null;
    public string? LoadWarning { get; private init; }

    public List<string> Tabs { get; private set; } = [];
    public string? CurrentTab { get; private set; }

    /// <summary>The tab to show when the program starts without a file.</summary>
    public string? StartTab => Tabs.Find(t => t == CurrentTab) ?? Tabs.FirstOrDefault();
    public string Author { get; set; } = Environment.UserName;
    public bool PanelOpen { get; set; }
    public WatermarkSettings Watermark { get; set; } = WatermarkSettings.Default;

    /// <summary>How text that the user adds to pages looks. The size is in points.</summary>
    public (double Size, PdfColor Color, bool Bold) Text { get; set; } = (14, new PdfColor(0, 0, 0), false);
    public Dictionary<AnnotationKind, PdfColor> Colors { get; } = new()
    {
        [AnnotationKind.Highlight] = Palette[0].Color, [AnnotationKind.Note] = Palette[0].Color,
        [AnnotationKind.Underline] = Palette[5].Color, [AnnotationKind.StrikeOut] = Palette[5].Color,
    };

    public static IReadOnlyList<(string Name, PdfColor Color)> Palette { get; } =
    [
        ("黃色", new(255, 225, 60)), ("綠色", new(140, 224, 140)), ("藍色", new(140, 200, 255)),
        ("粉紅色", new(255, 160, 200)), ("橘色", new(255, 180, 80)), ("紅色", new(224, 60, 60)),
    ];

    public ViewState Find(string path) => _seen.FindLast(s => PageTools.SamePath(s.Path, path)).State;

    public void Remember(DocTab tab)
    {
        if (tab.Temporary || tab.View is not { } view || Attachments.IsCopy(tab.Path)) return;
        _seen.RemoveAll(s => string.Equals(s.Path, tab.Path, StringComparison.OrdinalIgnoreCase));
        _seen.Add((tab.Path, view.State));
        if (_seen.Count > MaxSeen) _seen.RemoveAt(0);
    }

    /// <param name="alone">
    /// For a window beside the one that keeps the state: it brings back no tabs and saves nothing.
    /// </param>
    public static AppState Load(bool alone = false, string? file = null)
    {
        var state = new AppState { _file = file ?? FilePath };
        try
        {
            using var reader = File.OpenText(state._file);
            while (reader.ReadLine() is { } line) state.Read(line.Split('\t'));
            // Older files can name a selected tab beyond the limit. Only restore it if it really was a tab.
            if (!alone && state.Tabs.Count == MaxTabs && state.CurrentTab is { } selected
                && Path.IsPathFullyQualified(selected) && !state.Tabs.Contains(selected))
            {
                reader.DiscardBufferedData();
                reader.BaseStream.Position = 0;
                while (reader.ReadLine() is { } entry)
                    if (entry == $"tab\t{selected}")
                    {
                        state.Tabs[^1] = selected;
                        break;
                    }
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Do not replace an unreadable session with an empty or partly read one.
            state = new AppState
            {
                _file = null,
                LoadWarning = alone ? null : "無法讀取 state.txt。本次不會儲存設定與頁籤，文件收件匣也已停用。請確認檔案可讀後重新啟動 FastPdf。",
            };
        }
        if (alone) (state.Tabs, state.CurrentTab, state._file) = ([], null, null);
        return state;
    }

    private void Read(string[] line)
    {
        switch (line)
        {
            case ["tab", { Length: > 0 } path] when Tabs.Count < MaxTabs && Path.IsPathFullyQualified(path):
                Tabs.Add(path);
                break;
            case ["current", var path]:
                CurrentTab = path;
                break;
            case ["author", { Length: > 0 and <= 100 } author]:
                Author = author;
                break;
            case ["panel", var open]:
                PanelOpen = open == "1";
                break;
            case ["color", var name, var value] when Enum.TryParse<AnnotationKind>(name, out var kind) && Colors.ContainsKey(kind) && ColorOf(value) is { } color:
                Colors[kind] = color;
                break;
            case ["text", var size, var value, var bold] when Number(size, 4, 200) is { } points && ColorOf(value) is { } color:
                Text = (points, color, bold == "1");
                break;
            case ["watermark", var useImage, var size, var opacity, var angle, var value, var place, var under, var text, var image] when
                Number(size, 0.02, 1) is { } part && Number(opacity, 0.02, 1) is { } strength && Number(angle, -180, 180) is { } degrees &&
                ColorOf(value) is { } color && Enum.TryParse<MarkPlace>(place, out var where) && Enum.IsDefined(where):
                Watermark = new WatermarkSettings(useImage == "1", text, image, part, strength, degrees, color, where, under == "1");
                break;
            case ["watermark-sha256", { Length: 64 } hash] when Watermark.UseImage && hash.All(char.IsAsciiHexDigit):
                Watermark = Watermark with { ImageHash = hash };
                break;
            case ["seen", var position, var zoom, var turns, { Length: > 0 } path] when
                double.TryParse(position, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && p is >= 0 and < int.MaxValue &&
                double.TryParse(zoom, NumberStyles.Float, CultureInfo.InvariantCulture, out var z) && z is >= 0 and <= PdfView.MaxZoom &&
                int.TryParse(turns, NumberStyles.None, CultureInfo.InvariantCulture, out var t) && Path.IsPathFullyQualified(path):
                _seen.Add((path, new ViewState(p, z, t & 3)));
                break;
        }
    }

    private static PdfColor? ColorOf(string value) => uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
        ? new PdfColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : null;

    private static double? Number(string value, double from, double to) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number >= from && number <= to ? number : null;

    private static string Write(PdfColor color) => $"{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>Capture the current selection and position before a temporary visit changes the view.</summary>
    internal void RememberSession(IEnumerable<DocTab> tabs, DocTab? current)
    {
        var previous = Tabs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Tabs = [];
        foreach (var tab in tabs)
        {
            if (Attachments.IsCopy(tab.Path) || (tab.Temporary || tab.NeedsConnectionCheck) && !previous.Contains(tab.Path)) continue;
            Tabs.Add(tab.Path);
            Remember(tab);
        }
        var selected = current is { Temporary: false, NeedsConnectionCheck: false } ? current.Path : CurrentTab;
        CurrentTab = selected is not null && Tabs.Contains(selected, StringComparer.OrdinalIgnoreCase) ? selected : null;
    }

    internal List<string> Snapshot(IEnumerable<DocTab> tabs, DocTab? current)
    {
        RememberSession(tabs, current);
        var lines = new List<string> { $"author\t{Author}", $"panel\t{(PanelOpen ? 1 : 0)}" };
        lines.AddRange(Colors.Select(c => $"color\t{c.Key}\t{Write(c.Value)}"));
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"text\t{Text.Size:0.#}\t{Write(Text.Color)}\t{(Text.Bold ? 1 : 0)}"));
        var w = Watermark;
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"watermark\t{(w.UseImage ? 1 : 0)}\t{w.Size:0.###}\t{w.Opacity:0.###}\t{w.Angle:0.#}\t{Write(w.Color)}\t{w.Place}\t{(w.Under ? 1 : 0)}\t{SafeText.Line(w.Text)}\t{w.ImagePath}"));
        if (w.UseImage && w.ImageHash is { } hash) lines.Add($"watermark-sha256\t{hash}");
        var saved = Tabs.Take(MaxTabs).ToList();
        if (Tabs.Count > MaxTabs && CurrentTab is not null && !saved.Contains(CurrentTab, StringComparer.OrdinalIgnoreCase))
            saved[^1] = CurrentTab;
        lines.AddRange(saved.Select(t => $"tab\t{t}"));
        if (CurrentTab is not null) lines.Add($"current\t{CurrentTab}");
        lines.AddRange(_seen.Select(s => string.Create(CultureInfo.InvariantCulture, $"seen\t{s.State.Position:0.####}\t{s.State.Zoom:0.####}\t{s.State.Turns}\t{s.Path}")));
        return lines;
    }

    public void Save(IEnumerable<DocTab> tabs, DocTab? current)
    {
        var lines = Snapshot(tabs, current);
        if (_file is not { } file) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file + ".new", lines);
            File.Move(file + ".new", file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Forgetting the open tabs is not worth a message.
        }
    }
}
