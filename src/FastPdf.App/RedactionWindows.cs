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
    private bool _looking = true;
    private readonly List<SearchGap> _gaps = [];
    private int _checkedPages;
    private SearchGapReason _left = SearchGapReason.NotReached;

    /// <summary>The user wants to see a place in the document.</summary>
    public event Action<SearchHit>? Shown;

    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>What has not been looked at, or not yet.</summary>
    public IReadOnlyList<SearchGap> Gaps => [.. _gaps, .. Enumerable.Range(_checkedPages, _document.PageCount - _checkedPages).Select(p => new SearchGap(p, _left))];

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
        MayGo = false;
        Tell("尋找中…");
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
        if (!_looking) Tell(SearchGaps.Status(_entries.Count, _entries.Count(e => e.IsTicked), Gaps.Count == 0));
    }

    public async Task LookAsync()
    {
        var interrupted = false;
        try
        {
            while (_checkedPages < _document.PageCount && _entries.Count < MostRows)
            {
                var page = _checkedPages;
                var found = await _document.FindPersonalDataAsync(page, _closed.Token);
                _gaps.AddRange(found.Gaps.Select(reason => new SearchGap(page, reason)));
                foreach (var hit in found.Hits.Where(h => !h.Place.Rects.All(r => IsMarked(h.Place.Page, r)))) _entries.Add(new Entry(hit));
                _checkedPages = page + 1;
                if (page % 10 == 9) Tell($"尋找中 {page + 1} / {_document.PageCount} 頁");
            }
            if (_entries.Count >= MostRows) _left = SearchGapReason.ListFull;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e)
        {
            // Nobody waits for this, so anything that got past here would leave the list looking unfinished for no reason.
            if (_closed.IsCancellationRequested) return;
            interrupted = true;
            _left = SearchGapReason.Interrupted;
            ProblemLog.Report(ProblemStage.Search, e);
            Tell($"還沒查完，尋找中斷。{Problems.Explain(e)}");
        }
        _looking = false;
        MayGo = true;
        if (!interrupted) Count();
        // Tick changes replace the status text. Keep an incomplete search visible alongside any partial results.
        var notes = SearchGaps.Describe(Gaps);
        _unchecked.Text = string.Join('\n', notes);
        _unchecked.IsVisible = notes.Count > 0;
    }

    private bool IsMarked(int page, PageRect r) =>
        _marks.Any(m => m.Page == page && m.Bounds.X <= r.X && m.Bounds.Y <= r.Y && m.Bounds.X + m.Bounds.Width >= r.X + r.Width && m.Bounds.Y + m.Bounds.Height >= r.Y + r.Height);

    protected override Task RunAsync(CancellationToken ct)
    {
        if (_looking) return Task.CompletedTask;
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
    private readonly IReadOnlyList<SearchGap> _earlier;
    private IReadOnlyList<SearchGap> _restGaps = [];
    private int _skipped, _tooShort;

    /// <summary>The user marked further places from here.</summary>
    public event Action<IReadOnlyList<RedactionArea>>? MoreMarks;

    /// <param name="earlier">What the searches for things to mark could not look at.</param>
    public CleanFileWindow(PdfDocument document, List<RedactionArea> marks, IReadOnlyList<SearchGap>? earlier = null) : base("產生清除後的新檔", "選擇位置並產生…")
    {
        _earlier = earlier ?? [];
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
            var repeated = await _document.FindUnmarkedAsync([.. _marks], null, ct);
            var (rest, skipped) = repeated;
            (_restGaps, _skipped, _tooShort) = (repeated.Gaps, skipped, repeated.TooShort);
            var missed = SearchGaps.Unfinished(repeated.Gaps, skipped, repeated.TooShort);
            if (missed.Count > 0)
            {
                await Dialogs.ShowAsync(this, "還沒查完", $"檢查其他地方有沒有相同的文字時，下列部分沒有查完：\n\n{string.Join('\n', missed)}\n\n請自己確認。");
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
        // One copy of the choices for the file, the count of pages and the summary.
        var (all, areas) = (_all.IsChecked == true, _marks.ToArray());
        if (await AskOutputAsync("清除後的新檔", Path.GetFileNameWithoutExtension(_document.FilePath) + "-已清除", _document.FilePath) is not { } output) return;
        var pictures = all ? _document.PageCount : areas.Select(m => m.Page).Distinct().Count();
        Tell("處理中…");
        var result = await _document.SaveRedactedAsync(output, areas, all, MainWindow.Jpeg,
            new Progress<int>(n => Tell(n < pictures ? $"處理中 {n} / {pictures} 頁" : "正在寫入並檢查新檔…")), ct);
        Finish(new CleanFile(output, Describe(output, result, all, SearchGaps.Unfinished(_earlier.Concat(_restGaps).Distinct().OrderBy(g => g.Page), _skipped, _tooShort))));
    }

    public static string Describe(string path, RedactionResult result, bool all, IReadOnlyList<string>? unfinished = null)
    {
        var missed = unfinished is { Count: > 0 } ? $"還沒查完，不能當作已經清乾淨。請自己確認：\n{string.Join('\n', unfinished)}\n\n" : "";
        var text = $"{SafeText.FileName(path)}\n\n{missed}已清除 {result.Areas} 處。檢查過新檔：標示的範圍都是黑色，那些頁面沒有任何文字，附件、書籤和便利貼也沒有帶過去。";
        if (all) text += "\n\n整份文件都已轉成圖片。";
        else text += "\n\n沒有標示的頁面仍是文字。看不見的文字會留著，字型資料裡也可能看得出清除的部分用過哪些字（沒有順序）。要交給外部時，建議改用整份轉成圖片。";
        if (!all && result.OtherPictures.Count > 0)
            text += $"\n\n第 {string.Join("、", PageRanges.Join(result.OtherPictures.Select(p => p + 1)).Take(12))} 頁沒有標示，但裡面有隱藏或特殊的內容，為了安全也轉成圖片。";
        if (result.BackupNote is { } note) text += $"\n\n{note}";
        return text + "\n\n交出檔案前，請打開新檔從頭看一次。";
    }
}
