using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Lists what may be personal data. Nothing is ticked until the user ticks it.</summary>
internal sealed class PersonalDataWindow : ToolWindow
{
    private const int MostRows = 5000;

    public sealed class Entry(PersonalDataHit hit)
    {
        public PersonalDataHit Hit { get; } = hit;
        public bool IsTicked { get; set; }
    }

    private readonly PdfDocument _document;
    private readonly IReadOnlyList<RedactionArea> _marks;
    private readonly ObservableCollection<Entry> _entries = [];
    private readonly TextBlock _unchecked = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), IsVisible = false };
    private readonly CancellationTokenSource _closed = new();
    private bool _looking;

    /// <summary>The user wants to see a place in the document.</summary>
    public event Action<SearchHit>? Shown;

    public IReadOnlyList<Entry> Entries => _entries;

    public PersonalDataWindow(PdfDocument document, IReadOnlyList<RedactionArea> marks) : base("疑似個資", "標示勾選的項目")
    {
        _document = document;
        _marks = marks;
        Width = 620;
        Height = 520;
        var list = SidePanel.Rows<Entry>(_entries, RowOf);
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is Entry entry) Shown?.Invoke(entry.Hit.Place); };
        var help = new TextBlock
        {
            Text = "請逐項確認並勾選要清除的內容。點一下項目，後面的文件會移到那個位置。這份清單可能有遺漏或誤判。",
            TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 0, 0, 10),
        };
        DockPanel.SetDock(help, Dock.Top);
        DockPanel.SetDock(_unchecked, Dock.Bottom);
        var body = new DockPanel();
        body.Children.AddRange([help, _unchecked, new Border { BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Background = Brushes.White, Child = list }]);
        Build(body);
        Opened += (_, _) => _ = LookAsync();
        Closed += (_, _) => _closed.Cancel();
    }

    public static string NameOf(PersonalDataKind kind) => kind switch
    {
        PersonalDataKind.IdNumber => "身分證或居留證號",
        PersonalDataKind.Passport => "護照號碼",
        PersonalDataKind.Card => "信用卡號",
        PersonalDataKind.Account => "帳號或長數字",
        PersonalDataKind.Mobile => "手機",
        PersonalDataKind.Phone => "電話",
        PersonalDataKind.Email => "電子郵件",
        PersonalDataKind.Address => "地址",
        PersonalDataKind.Birthday => "生日",
        PersonalDataKind.Name => "姓名",
        _ => "統一編號",
    };

    private Control RowOf(Entry entry)
    {
        var place = entry.Hit.Place;
        var tick = new CheckBox { IsChecked = entry.IsTicked, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        AutomationProperties.SetName(tick, $"清除{NameOf(entry.Hit.Kind)}，第 {place.Page + 1} 頁");
        tick.IsCheckedChanged += (_, _) =>
        {
            entry.IsTicked = tick.IsChecked == true;
            Count();
        };
        var text = SearchPanel.Shown(place);
        text.MaxLines = 1;
        var row = new DockPanel { Margin = new Thickness(-6, -4) };
        DockPanel.SetDock(tick, Dock.Left);
        row.Children.AddRange([tick, new StackPanel
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = $"第 {place.Page + 1} 頁　{NameOf(entry.Hit.Kind)}{(entry.Hit.IsCertain ? "（檢查碼相符）" : "")}", Foreground = Look.QuietInk, FontSize = 12 },
                text,
            },
        }]);
        return row;
    }

    private void Count()
    {
        if (!_looking) Tell(_entries.Count == 0 ? "沒有找到疑似個資，仍請自己再看一次。" : $"找到 {_entries.Count} 項，已勾選 {_entries.Count(e => e.IsTicked)} 項");
    }

    public async Task LookAsync()
    {
        var skipped = new List<int>();
        var checkedPages = 0;
        var interrupted = false;
        _looking = true;
        try
        {
            for (var page = 0; page < _document.PageCount && _entries.Count < MostRows; page++)
            {
                var found = await _document.FindPersonalDataAsync(page, _closed.Token);
                if (!found.IsChecked) skipped.Add(page + 1);
                foreach (var hit in found.Hits.Where(h => !h.Place.Rects.All(r => IsMarked(h.Place.Page, r)))) _entries.Add(new Entry(hit));
                checkedPages = page + 1;
                if (page % 10 == 9) Tell($"尋找中 {page + 1} / {_document.PageCount} 頁");
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (_closed.IsCancellationRequested) return;
            interrupted = true;
            ProblemLog.Report(ProblemStage.Search, e);
            Tell($"尋找中斷。{Problems.Explain(e)}");
        }
        finally { _looking = false; }
        if (!interrupted) Count();
        const int most = 12;
        var ranges = PageRanges.Join(skipped);
        var notes = new List<string>();
        // Tick changes replace the status text. Keep an incomplete search visible alongside any partial results.
        if (interrupted) notes.Add($"尋找中斷，從第 {checkedPages + 1} 頁起尚未完成檢查，請自行確認。");
        else if (checkedPages < _document.PageCount) notes.Add($"找到的項目太多，只檢查到第 {checkedPages} 頁，後面的頁面沒有檢查。");
        if (skipped.Count > 0) notes.Add($"第 {string.Join("、", ranges.Take(most))}{(ranges.Count > most ? "…" : "")} 頁沒有可以檢查的文字（例如掃描頁），請自己看過並框選。");
        _unchecked.Text = string.Join('\n', notes);
        _unchecked.IsVisible = notes.Count > 0;
    }

    private bool IsMarked(int page, PageRect r) =>
        _marks.Any(m => m.Page == page && m.Bounds.X <= r.X && m.Bounds.Y <= r.Y && m.Bounds.X + m.Bounds.Width >= r.X + r.Width && m.Bounds.Y + m.Bounds.Height >= r.Y + r.Height);

    protected override Task RunAsync(CancellationToken ct)
    {
        var chosen = _entries.Where(e => e.IsTicked).Select(e => e.Hit.Place).ToArray();
        if (chosen.Length == 0) Tell("還沒有勾選任何項目。");
        else Finish(chosen);
        return Task.CompletedTask;
    }
}

/// <summary>The new file, and what the user should know about it.</summary>
internal sealed record CleanFile(string Path, string Summary);

/// <summary>Makes the new file without the marked parts.</summary>
internal sealed class CleanFileWindow : ToolWindow
{
    private readonly PdfDocument _document;
    private readonly List<RedactionArea> _marks;
    private readonly CheckBox _all = new()
    {
        IsChecked = true,
        Content = new TextBlock { Text = "整份文件都轉成圖片（建議）\n取消勾選時，其他頁面仍可以搜尋和複製，但新檔可能留有看不見的文字，字型資料裡也可能看得出清除的部分用過哪些字。", TextWrapping = TextWrapping.Wrap },
    };
    private readonly TextBlock _count = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private bool _askedAboutRest;

    /// <summary>The user marked further places from here.</summary>
    public event Action<IReadOnlyList<RedactionArea>>? MoreMarks;

    public CleanFileWindow(PdfDocument document, List<RedactionArea> marks) : base("產生清除後的新檔", "選擇位置並產生…")
    {
        _document = document;
        _marks = marks;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowCount();
        Build(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                _count,
                new TextBlock
                {
                    Text = "有標示的頁面會變成圖片，標示的範圍塗黑。附件、文件屬性、書籤、連結和便利貼不會帶到新檔。原檔不會改變。" +
                           (document.IsEncrypted ? "\n\n原檔有密碼或權限保護，新檔不會有。" : "") + (document.IsSigned ? "\n\n原檔有數位簽章，新檔不會有。" : ""),
                    TextWrapping = TextWrapping.Wrap,
                },
                _all,
            },
        });
    }

    private void ShowCount() => _count.Text = $"已標示 {_marks.Count} 處，在 {_marks.Select(m => m.Page).Distinct().Count()} 頁裡。";

    protected override async Task RunAsync(CancellationToken ct)
    {
        if (!_askedAboutRest)
        {
            Tell("檢查其他地方有沒有相同的文字…");
            var (rest, skipped) = await _document.FindUnmarkedAsync([.. _marks], null, ct);
            if (skipped > 0)
            {
                await Dialogs.ShowAsync(this, "有些文字沒有檢查", $"標示的文字很多或很長，其中 {skipped} 行沒有檢查是否也出現在其他地方。\n\n請自己用搜尋確認其他頁面。");
                Tell("");
            }
            if (rest.Count > 0)
            {
                var places = rest.SelectMany(r => r.Hits).ToArray();
                var lines = rest.Take(6).Select(r => $"「{SafeText.Line(r.Text)}」：第 {string.Join("、", r.Hits.Select(h => h.Page + 1).Distinct().Take(8))}{(r.Hits.Select(h => h.Page).Distinct().Count() > 8 ? "…" : "")} 頁");
                var answer = await Dialogs.ChooseAsync(this, "其他地方還有相同的文字",
                    $"標示過的文字，還有 {places.Length} 處沒有標示：\n\n{string.Join('\n', lines)}{(rest.Count > 6 ? "\n…" : "")}\n\n要一起清除嗎？",
                    ("返回", 0, false), ("不用，照原來的標示", 1, false), ("一起清除", 2, true));
                Tell("");
                if (answer == 0) return;
                if (answer == 2)
                {
                    MoreMarks?.Invoke([.. places.SelectMany(h => h.Rects.Select(r => MainWindow.Over(h.Page, r)))]);
                    ShowCount();
                }
            }
            _askedAboutRest = true;
        }
        if (await AskOutputAsync("清除後的新檔", Path.GetFileNameWithoutExtension(_document.FilePath) + "-已清除", _document.FilePath) is not { } output) return;
        var pictures = _all.IsChecked == true ? _document.PageCount : _marks.Select(m => m.Page).Distinct().Count();
        Tell("處理中…");
        var result = await _document.SaveRedactedAsync(output, [.. _marks], _all.IsChecked == true, MainWindow.Jpeg,
            new Progress<int>(n => Tell(n < pictures ? $"處理中 {n} / {pictures} 頁" : "正在寫入並檢查新檔…")), ct);
        Finish(new CleanFile(output, Describe(output, result, _all.IsChecked == true)));
    }

    public static string Describe(string path, RedactionResult result, bool all)
    {
        var text = $"{SafeText.FileName(path)}\n\n已清除 {result.Areas} 處。檢查過新檔：標示的範圍都是黑色，那些頁面沒有任何文字，附件、書籤和便利貼也沒有帶過去。";
        if (all) text += "\n\n整份文件都已轉成圖片。";
        else text += "\n\n沒有標示的頁面仍是文字。看不見的文字會留著，字型資料裡也可能看得出清除的部分用過哪些字（沒有順序）。要交給外部時，建議改用整份轉成圖片。";
        if (!all && result.OtherPictures.Count > 0)
            text += $"\n\n第 {string.Join("、", PageRanges.Join(result.OtherPictures.Select(p => p + 1)).Take(12))} 頁沒有標示，但裡面有隱藏或特殊的內容，為了安全也轉成圖片。";
        return text + "\n\n交出檔案前，請打開新檔從頭看一次。";
    }
}
