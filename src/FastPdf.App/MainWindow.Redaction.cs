using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FastPdf.Engine;
using SkiaSharp;

namespace FastPdf.App;

/// <summary>Taking confidential parts out for good. It is only on after the user chose it, and the user marks what goes.</summary>
internal sealed partial class MainWindow
{
    private const string RedactHint = "拖曳框選，或點一下整行。再點一次取消";

    private readonly TextBlock _marked = Look.Label();
    private Button? _makeClean;
    private bool _redactionExplained;

    private StackPanel RedactionTools()
    {
        Button Tool(string text, string tip, Func<Task> action, bool primary = false)
        {
            var button = new Button { Classes = { primary ? "bar" : "quiet" }, Content = text, Height = 28, Padding = new Thickness(12, 0), VerticalContentAlignment = VerticalAlignment.Center };
            if (primary) button.Background = Look.Bar;
            Describe(button, text, tip);
            button.Click += (_, _) => _ = RunSafely(action);
            return button;
        }
        _makeClean = Tool("產生新檔…", "另存一份已經清除標示範圍的新檔，原檔不變", MakeCleanFileAsync, primary: true);
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false,
            Children =
            {
                Tool("找疑似個資…", "列出疑似身分證字號、電話、帳號等內容，由您逐項勾選", FindPersonalDataAsync),
                Tool("標示相同文字…", "輸入文字，標示整份文件裡所有相同的地方", MarkSameTextAsync),
                _marked, _makeClean,
            },
        };
    }

    public async Task StartRedactingAsync()
    {
        if (_current is not { Document: { CanEditContent: true } })
        {
            await EditableAsync();
            return;
        }
        if (!_redactionExplained && _options.SelfTestFolder is null)
        {
            if (!await Dialogs.ConfirmAsync(this, "清除機密資料",
                    "1. 標示要清除的範圍：在頁面上框選，或請程式找出疑似個資，再由您逐項勾選。\n" +
                    "2. 按「產生新檔」。標示的範圍會塗黑，而且底下的內容會真的移除，無法復原。原檔不會改變。\n\n" +
                    "有標示的頁面會變成圖片，所以那幾頁不能再搜尋或複製文字。附件、文件屬性、書籤、連結和便利貼不會帶到新檔。\n\n" +
                    "程式找不到所有的機密資料，交出檔案前請自己再看一次。", "開始標示", "取消")) return;
            _redactionExplained = true;
        }
        await StartEditingAsync(EditTool.Redact);
    }

    /// <summary>Text boxes sit tightly around the letters, so a mark is a little larger.</summary>
    public static RedactionArea Over(int page, PageRect r) => new(page, new PageRect(r.X - 1, r.Y - 1.5, r.Width + 2, r.Height + 3));

    private void Mark(DocTab tab, IEnumerable<RedactionArea> areas)
    {
        var before = tab.Marks.Count;
        var known = new HashSet<RedactionArea>(tab.Marks);
        foreach (var area in areas)
            if (known.Add(area)) tab.Marks.Add(area);
        if (tab.Marks.Count > before)
        {
            tab.MarkSteps.Push(before);
            tab.HasUnusedMarks = true;
        }
        MarksChanged(tab);
    }

    private void MarksChanged(DocTab tab)
    {
        tab.View?.InvalidateVisual();
        UpdateCommands();
    }

    private void UpdateMarks()
    {
        var count = _current?.Marks.Count ?? 0;
        _marked.Text = $"已標示 {count} 處";
        // Not while a search is still adding places.
        if (_makeClean is not null) _makeClean.IsEnabled = count > 0 && _current?.Searching is 0;
    }

    /// <summary>Takes back the last marks that were added.</summary>
    private void UndoMarks(DocTab tab)
    {
        if (tab.MarkSteps.TryPop(out var count) && count < tab.Marks.Count) tab.Marks.RemoveRange(count, tab.Marks.Count - count);
        MarksChanged(tab);
    }

    public async Task MarkAtAsync(DocTab tab, int page, Point at)
    {
        var index = tab.Marks.FindLastIndex(m => m.Page == page && new Rect(m.Bounds.X, m.Bounds.Y, m.Bounds.Width, m.Bounds.Height).Contains(at));
        if (index >= 0)
        {
            tab.Marks.RemoveAt(index);
            // Counts from before would now cut in the wrong place.
            tab.MarkSteps.Clear();
            MarksChanged(tab);
            return;
        }
        if (PdfView.LineAt(await tab.Document!.GetContentAsync(page), at) is { } line) Mark(tab, [Over(page, line.Bounds)]);
        else Notify("這裡沒有文字，請拖曳框住要清除的範圍");
    }

    public async Task FindPersonalDataAsync()
    {
        if (_current is not { Document: { } document, View: { } view } tab) return;
        var window = new PersonalDataWindow(document, tab.Marks);
        window.Shown += hit => view.BringIntoView(hit.Page, hit.Rects[0]);
        var chosen = await window.ShowDialog<IReadOnlyList<SearchHit>?>(this);
        tab.PersonalGaps = window.Gaps;
        if (chosen is { Count: > 0 }) Mark(tab, chosen.SelectMany(h => h.Rects.Select(r => Over(h.Page, r))));
    }

    private const int MostSame = 50_000;

    private async Task MarkSameTextAsync()
    {
        if (_current is not { Document: { } document } tab) return;
        var text = await Dialogs.AskTextAsync(this, "標示相同文字", "整份文件裡和這段文字相同的地方都會標示出來，產生新檔前可以再取消。", "");
        if (string.IsNullOrWhiteSpace(text)) return;
        Notify("尋找中…");
        var hits = new List<SearchHit>();
        var gaps = new List<SearchGap>();
        tab.Searching++;
        UpdateMarks();
        try
        {
            for (var page = 0; page < document.PageCount; page++)
            {
                if (hits.Count >= MostSame)
                {
                    gaps.Add(new SearchGap(page, SearchGapReason.ListFull));
                    continue;
                }
                var found = await document.SearchPageAsync(page, text);
                // A page that cannot be read is named by both.
                gaps.AddRange(found.Gaps.Union(await document.FindUnsearchedAsync(page)).Select(reason => new SearchGap(page, reason)));
                hits.AddRange(found.Hits);
            }
        }
        finally
        {
            tab.Searching--;
            UpdateMarks();
        }
        Mark(tab, hits.SelectMany(h => h.Rects.Select(r => Over(h.Page, r))));
        tab.TextGaps.UnionWith(gaps);
        if (gaps.Count > 0)
        {
            var marked = hits.Count == 0 ? "目前沒有找到這段文字" : $"已標示 {hits.Count} 處";
            var tip = gaps.Any(g => g.Reason is SearchGapReason.TooMany or SearchGapReason.ListFull) ? "\n\n出現太多次時，請改用比較長的文字，或直接框選整個範圍。" : "";
            await Dialogs.ShowAsync(this, "還沒查完", $"{marked}，但下列地方沒有查完，可能還有沒標示的地方：\n\n{string.Join('\n', SearchGaps.Describe(gaps))}{tip}");
            return;
        }
        Notify(hits.Count == 0 ? "找不到這段文字。掃描頁或圖片裡的字要自己框選" : $"已標示 {hits.Count} 處，在 {hits.Select(h => h.Page).Distinct().Count()} 頁裡");
    }

    private async Task MakeCleanFileAsync()
    {
        if (_current is not { Document: { } document } tab || tab.Marks.Count == 0) return;
        if (tab.Searching > 0)
        {
            Notify("還在尋找，完成後才能產生新檔");
            return;
        }
        await IdleAsync();
        var window = new CleanFileWindow(document, tab.Marks, [.. tab.PersonalGaps, .. tab.TextGaps]);
        window.MoreMarks += areas => Mark(tab, areas);
        if (await window.ShowDialog<CleanFile?>(this) is not { } file) return;
        tab.HasUnusedMarks = false;
        if (await Dialogs.ConfirmAsync(this, "新檔已經產生", file.Summary, "開啟新檔", "關閉"))
        {
            SetEditTool(EditTool.None);
            await OpenNewestAsync(file.Path);
        }
    }

    public static byte[]? Jpeg(byte[] pixels, int width, int height)
    {
        const int quality = 88;
        using var data = SKData.CreateCopy(pixels);
        using var image = SKImage.FromPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque), data);
        using var encoded = image?.Encode(SKEncodedImageFormat.Jpeg, quality);
        return encoded?.ToArray();
    }
}
