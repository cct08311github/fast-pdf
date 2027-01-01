using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

internal enum PanelSection { Pages, Contents, Annotations, Search }

/// <summary>The panel beside a document: page pictures, contents, annotations and search. Each part is built when first shown.</summary>
internal sealed class SidePanel : DockPanel
{
    public const double PanelWidth = 264;

    private readonly PdfDocument _document;
    private readonly PdfView _view;
    private readonly Decorator _body = new();
    private readonly Dictionary<PanelSection, ToggleButton> _buttons = [];
    private PageGrid? _pages;
    private Control? _pagesHost, _contents;
    private AnnotationList? _annotations;

    public SearchPanel Search { get; }
    public PanelSection Section { get; private set; }

    /// <summary>The user picked an annotation in the list.</summary>
    public event Action<PdfAnnotation>? AnnotationPicked;

    public SidePanel(PdfDocument document, PdfView view)
    {
        _document = document;
        _view = view;
        Search = new SearchPanel(document, view);
        Width = PanelWidth;
        Background = Look.Bar;
        var row = new UniformGrid { Rows = 1, Margin = new Thickness(6, 6, 6, 4) };
        foreach (var (section, name) in new[] { (PanelSection.Pages, "縮圖"), (PanelSection.Contents, "目錄"), (PanelSection.Annotations, "標註"), (PanelSection.Search, "搜尋") })
        {
            var button = new ToggleButton { Content = name, Classes = { "bar" }, Height = 30, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => Show(section);
            _buttons[section] = button;
            row.Children.Add(button);
        }
        SetDock(row, Dock.Top);
        Children.AddRange([row, _body]);
    }

    public void Show(PanelSection section)
    {
        Section = section;
        foreach (var (key, button) in _buttons) button.IsChecked = key == section;
        _body.Child = section switch
        {
            PanelSection.Pages => _pagesHost ??= Pages(),
            PanelSection.Contents => _contents ??= new ContentsList(_document, _view),
            PanelSection.Annotations => _annotations ??= new AnnotationList(_document, a => AnnotationPicked?.Invoke(a)),
            _ => Search,
        };
        if (section == PanelSection.Search) Search.FocusBox();
    }

    private ScrollViewer Pages()
    {
        _pages = new PageGrid(_document, 150) { HorizontalAlignment = HorizontalAlignment.Center };
        _pages.PagePicked += page => _view.GoToPage(page);
        _pages.Loaded += (_, _) => _pages.ShowCurrent(_view.CurrentPage);
        return new ScrollViewer { Content = _pages };
    }

    public void ViewChanged()
    {
        if (Section == PanelSection.Pages && _pages is { IsLoaded: true }) _pages.ShowCurrent(_view.CurrentPage);
    }

    public void PageChanged(int page)
    {
        _pages?.PageChanged(page);
        _ = _annotations?.Reload(page);
        _ = Search.Reload(page);
    }

    public void AllPagesChanged()
    {
        _pages?.AllPagesChanged();
        _ = _annotations?.LoadAsync();
        Search.Repeat();
    }

    public static TextBlock Message(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(14, 10) };

    /// <summary>A list that only builds the rows in view. The template gets a new control for every row.</summary>
    public static ListBox Rows<T>(System.Collections.IEnumerable items, Func<T, Control> row) where T : class
    {
        var list = new ListBox
        {
            ItemsSource = items, Background = Brushes.Transparent, Padding = new Thickness(4, 0),
            ItemTemplate = new FuncDataTemplate<T>((item, _) => item is null ? new Panel() : row(item), supportsRecycling: false),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        return list;
    }
}

/// <summary>The document's bookmarks as a list that can be folded.</summary>
internal sealed class ContentsList : Decorator
{
    private const int OpenEverythingLimit = 60;

    private sealed record Row(OutlineItem Item, int Index, bool HasChildren);

    private readonly PdfDocument _document;
    private readonly PdfView _view;
    private readonly HashSet<int> _open = [];
    private readonly ObservableCollection<Row> _rows = [];
    private IReadOnlyList<OutlineItem> _items = [];

    public ContentsList(PdfDocument document, PdfView view)
    {
        _document = document;
        _view = view;
        Child = SidePanel.Message("讀取目錄中…");
        _ = Load();
    }

    private async Task Load()
    {
        try { _items = await _document.GetOutlineAsync(); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            ProblemLog.Report(ProblemStage.Outline, e);
            Child = SidePanel.Message("讀不到這份文件的目錄。");
            return;
        }
        if (_items.Count == 0)
        {
            Child = SidePanel.Message("這份文件沒有目錄。");
            return;
        }
        for (var i = 0; i < _items.Count; i++)
            if (HasChildren(i) && _items.Count <= OpenEverythingLimit) _open.Add(i);
        Fill();
        var list = SidePanel.Rows<Row>(_rows, RowOf);
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is Row row) _ = Go(row.Item); };
        Child = list;
    }

    private bool HasChildren(int i) => i + 1 < _items.Count && _items[i + 1].Level > _items[i].Level;

    private void Fill()
    {
        _rows.Clear();
        foreach (var row in Visible(0, int.MinValue)) _rows.Add(row);
    }

    /// <summary>The rows after <paramref name="start"/> that are deeper than <paramref name="level"/> and not folded away.</summary>
    private IEnumerable<Row> Visible(int start, int level)
    {
        var hiddenBelow = int.MaxValue;
        for (var i = start; i < _items.Count && _items[i].Level > level; i++)
        {
            if (_items[i].Level > hiddenBelow) continue;
            hiddenBelow = _open.Contains(i) ? int.MaxValue : _items[i].Level;
            yield return new Row(_items[i], i, HasChildren(i));
        }
    }

    private void Toggle(Row row)
    {
        var place = _rows.IndexOf(row);
        if (place < 0) return;
        if (_open.Remove(row.Index))
        {
            while (place + 1 < _rows.Count && _rows[place + 1].Item.Level > row.Item.Level) _rows.RemoveAt(place + 1);
        }
        else
        {
            _open.Add(row.Index);
            foreach (var child in Visible(row.Index + 1, row.Item.Level).ToArray()) _rows.Insert(++place, child);
        }
    }

    private Control RowOf(Row row)
    {
        var text = new TextBlock { Text = SafeText.Line(row.Item.Title), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(text, text.Text);
        var line = new DockPanel { Margin = new Thickness(Math.Min(row.Item.Level, 8) * 14 - 8, -3, -6, -3), Background = Brushes.Transparent };
        if (row.Item.Target is { } target)
        {
            var page = new TextBlock { Text = $"{target.Page + 1}", Foreground = Look.QuietInk, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(page, Dock.Right);
            line.Children.Add(page);
        }
        var fold = new Button { Classes = { "bar" }, Width = 20, Height = 22, Padding = default, IsEnabled = row.HasChildren, Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (row.HasChildren)
        {
            fold.Content = Look.Icon(_open.Contains(row.Index) ? Look.DownIcon : Look.RightIcon, 12);
            Avalonia.Automation.AutomationProperties.SetName(fold, "展開或收合");
        }
        fold.Click += (_, _) =>
        {
            Toggle(row);
            fold.Content = Look.Icon(_open.Contains(row.Index) ? Look.DownIcon : Look.RightIcon, 12);
        };
        line.Children.Add(fold);
        line.Children.Add(text);
        return line;
    }

    private async Task Go(OutlineItem item)
    {
        if (item.Target is not { } target) return;
        try { _view.GoTo(target.Page, await _document.LocateAsync(target)); }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException) { }
    }
}

/// <summary>All annotations of the document, in page order.</summary>
internal sealed class AnnotationList : Decorator
{
    private sealed record Row(PdfAnnotation Annotation, string Excerpt);

    private readonly PdfDocument _document;
    private readonly ObservableCollection<Row> _rows = [];
    private readonly ListBox _list;
    private readonly TextBlock _message = SidePanel.Message("讀取標註中…");
    private const int MaxRows = 10_000;
    private readonly DockPanel _content = new();
    private readonly TextBlock _more = SidePanel.Message($"標註太多，只列出前 {MaxRows} 個。");
    private bool _finished;
    private int _load;

    public AnnotationList(PdfDocument document, Action<PdfAnnotation> picked)
    {
        _document = document;
        _list = SidePanel.Rows<Row>(_rows, RowOf);
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is not Row row) return;
            _list.SelectedItem = null;
            picked(row.Annotation);
        };
        _more.IsVisible = false;
        DockPanel.SetDock(_more, Dock.Top);
        _content.Children.AddRange([_more, _list]);
        Child = _message;
        _ = LoadAsync();
    }

    public async Task LoadAsync()
    {
        var load = ++_load;
        _rows.Clear();
        (_finished, _more.IsVisible) = (false, false);
        for (var page = 0; page < _document.PageCount && _rows.Count < MaxRows; page++)
        {
            if (!await ReloadAsync(page) || load != _load) return;
        }
        _finished = true;
        Update();
    }

    public Task Reload(int page) => ReloadAsync(page);

    /// <summary>False when the document is closed, or its pages changed meanwhile.</summary>
    private async Task<bool> ReloadAsync(int page)
    {
        var load = _load;
        IReadOnlyList<(PdfAnnotation Annotation, string Excerpt)> found;
        try { found = await _document.ListAnnotationsAsync(page); }
        catch (OperationCanceledException) { return false; }
        catch (Exception e) when (e is InvalidOperationException or IOException) { return load == _load; }
        if (load != _load) return false;
        // Most often the page comes after all others.
        var at = _rows.Count > 0 && _rows[^1].Annotation.Page < page ? _rows.Count : 0;
        while (at < _rows.Count && _rows[at].Annotation.Page < page) at++;
        while (at < _rows.Count && _rows[at].Annotation.Page == page) _rows.RemoveAt(at);
        var room = Math.Max(0, MaxRows - _rows.Count);
        if (found.Count > room) _more.IsVisible = true;
        foreach (var (annotation, excerpt) in found.Take(room)) _rows.Insert(at++, new Row(annotation, excerpt));
        if (found.Count > 0 || _finished) Update();
        return true;
    }

    private void Update()
    {
        _message.Text = "這份文件沒有標註。選取文字後按工具列的「螢光筆」，就會加上第一個標註。";
        Child = _rows.Count > 0 ? _content : _message;
    }

    private static Control RowOf(Row row)
    {
        var a = row.Annotation;
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children =
            {
                new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(2), Background = Look.Brush(a.Color), BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = $"{Look.NameOf(a.Kind)} · 第 {a.Page + 1} 頁", Foreground = Look.QuietInk, FontSize = 12 },
            },
        };
        var panel = new StackPanel { Spacing = 2, Margin = new Thickness(-6, -2, -6, -2), Children = { head } };
        foreach (var (text, brush) in new[] { (row.Excerpt, Look.QuietInk), (a.Contents, Look.Ink) })
            if (SafeText.Line(text) is { Length: > 0 } line)
                panel.Children.Add(new TextBlock { Text = line, Foreground = brush, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
        return panel;
    }
}

/// <summary>Searches from the page in view onwards, and shows results while it is still looking.</summary>
internal sealed class SearchPanel : DockPanel
{
    private const int MaxHits = 5000;

    private readonly PdfDocument _document;
    private readonly PdfView _view;
    private readonly TextBox _box = new() { PlaceholderText = "搜尋文件內容", MinHeight = 32 };
    private readonly TextBlock _status = new() { Foreground = Look.QuietInk, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly ObservableCollection<SearchHit> _hits = [];
    private readonly ListBox _list;
    private readonly DispatcherTimer _wait = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Dictionary<int, List<SearchHit>> _byPage = [];
    private readonly HashSet<int> _changed = [];
    private readonly HashSet<int> _limitedPages = [];
    private readonly Dictionary<int, int> _reloads = [];
    private int _first, _revision;
    private CancellationTokenSource? _running;
    private string _query = "";
    private int _current = -1;
    private SearchHit? _wanted;
    private bool _changing;

    /// <summary>The user pressed Escape in the search box.</summary>
    public event Action? Closed;

    /// <summary>The user wants to search a whole folder.</summary>
    public event Action? FolderWanted;

    public string Query => _box.Text ?? "";
    public int HitCount => _hits.Count;
    public bool IsRunning => _running is not null;
    public string Status => _status.Text ?? "";

    public SearchPanel(PdfDocument document, PdfView view)
    {
        _document = document;
        _view = view;
        _list = SidePanel.Rows<SearchHit>(_hits, RowOf);
        _list.SelectionChanged += (_, _) => { if (!_changing && _list.SelectedIndex >= 0 && _list.SelectedIndex != _current) Go(_list.SelectedIndex); };
        _box.TextChanged += (_, _) => { _wait.Stop(); _wait.Start(); };
        _wait.Tick += (_, _) => { _wait.Stop(); if (Query != _query) Start(Query); };
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Closed?.Invoke();
            else if (e.Key == Key.Enter && (_box.Text ?? "") != _query) { _wait.Stop(); Start(_box.Text ?? ""); }
            else if (e.Key == Key.Enter) Next(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            else return;
            e.Handled = true;
        };

        var top = new StackPanel { Spacing = 4, Margin = new Thickness(8, 4) };
        var row = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (icon, name, step) in new[] { (Look.UpIcon, "上一筆（Shift+F3）", -1), (Look.DownIcon, "下一筆（F3）", 1) })
        {
            var button = new Button { Classes = { "bar" }, Content = Look.Icon(icon, 16), Height = 28 };
            Avalonia.Automation.AutomationProperties.SetName(button, name);
            ToolTip.SetTip(button, name);
            button.Click += (_, _) => Next(step);
            buttons.Children.Add(button);
        }
        SetDock(buttons, Dock.Right);
        row.Children.AddRange([buttons, _status]);
        var folder = new Button { Classes = { "quiet" }, Content = "搜尋整個資料夾…", Padding = new Thickness(10, 4), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        folder.Click += (_, _) => FolderWanted?.Invoke();
        top.Children.AddRange([_box, row, folder]);
        SetDock(top, Dock.Top);
        Children.AddRange([top, _list]);
    }

    public void FocusBox() => Dispatcher.UIThread.Post(() => { _box.Focus(); _box.SelectAll(); });

    /// <summary>Stops looking and takes the marks off the pages.</summary>
    public void Clear()
    {
        _box.Text = "";
        Start("");
    }

    /// <summary>Searches, and goes to a place that is already known instead of the first one.</summary>
    public void Find(string query, SearchHit place)
    {
        _box.Text = query;
        _wait.Stop();
        _view.GoToPage(place.Page);
        Start(query, place);
    }

    public void Start(string query, SearchHit? place = null)
    {
        _wanted = place;
        _running?.Cancel();
        _running = null;
        _query = query;
        _changed.Clear();
        _limitedPages.Clear();
        _reloads.Clear();
        _hits.Clear();
        _byPage = [];
        _current = -1;
        _view.SetHits(_byPage, null);
        _status.Text = "";
        if (query.Trim().Length > 0) _ = Run(query, _running = new CancellationTokenSource());
    }

    /// <summary>Looks again, because the text of the document changed.</summary>
    public void Repeat()
    {
        if (FolderSearch.HasQuery(_query)) Start(_query, _current >= 0 ? _hits[_current] : null);
    }

    /// <summary>Looks again on one page after its text changed. The window stays where it is.</summary>
    public async Task Reload(int page)
    {
        if (!FolderSearch.HasQuery(_query)) return;
        if (_running is not null) { _changed.Add(page); return; }
        var revision = _reloads[page] = ++_revision;
        var query = _query;
        PageSearch found;
        try { found = await _document.SearchPageAsync(page, query); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            if (_reloads.GetValueOrDefault(page) == revision) ShowStatus($"第 {page + 1} 頁搜尋結果無法更新。");
            return;
        }
        if (_running is not null || query != _query || _reloads.GetValueOrDefault(page) != revision) return;
        _reloads.Remove(page);
        var old = _hits.Where(h => h.Page == page).ToArray();
        // The first 1,000 hits can stay the same when only the next one changes.
        var limitChanged = UpdateLimit(page, found);
        if (old.Length == found.Hits.Count && old.Zip(found.Hits).All(p => p.First.Snippet == p.Second.Snippet &&
            p.First.MatchStart == p.Second.MatchStart && p.First.MatchLength == p.Second.MatchLength && p.First.Rects.SequenceEqual(p.Second.Rects)))
        {
            if (limitChanged) ShowStatus(null);
            return;
        }
        if (_hits.Count >= MaxHits || _hits.Count - old.Length + found.Hits.Count > MaxHits)
        {
            Repeat();
            return;
        }
        int Order(int p) => p < _first ? p + _document.PageCount : p;
        var at = _hits.TakeWhile(h => Order(h.Page) < Order(page)).Count();
        var chosen = _current < 0 ? null : _hits[_current];
        _current = -1;
        // The list may choose another row by itself, which must not move the pages.
        _changing = true;
        foreach (var hit in old) _hits.Remove(hit);
        foreach (var hit in found.Hits.Reverse()) _hits.Insert(at, hit);
        _changing = false;
        if (found.Hits.Count > 0) _byPage[page] = [.. found.Hits];
        else _byPage.Remove(page);
        if (chosen is not null)
        {
            var keep = chosen.Page == page ? found.Hits.FirstOrDefault(h => h.Rects.SequenceEqual(chosen.Rects)) : chosen;
            if (keep is not null) _current = _hits.IndexOf(keep);
        }
        if (_current < 0) _current = Math.Min(at, _hits.Count - 1);
        _list.SelectedIndex = _current;
        _view.SetHits(_byPage, _current >= 0 ? _hits[_current] : null);
        if (_hits.Count == 0) _status.Text = "找不到。";
        else ShowStatus(null);
    }

    private async Task Run(string query, CancellationTokenSource stop)
    {
        var (start, count, hasText) = (_wanted?.Page ?? _view.CurrentPage, _document.PageCount, false);
        _first = start;
        try
        {
            for (var i = 0; i < count && _hits.Count < MaxHits; i++)
            {
                var page = (start + i) % count;
                PageSearch found;
                try { found = await _document.SearchPageAsync(page, query, stop.Token); }
                catch (InvalidOperationException) { found = new PageSearch([], false); }
                if (_running != stop) return;
                hasText |= found.HasText;
                var limitChanged = UpdateLimit(page, found);
                if (found.Hits.Count > 0)
                {
                    _byPage[page] = [.. found.Hits.Take(MaxHits - _hits.Count)];
                    foreach (var hit in _byPage[page]) _hits.Add(hit);
                    if (_current < 0) Go(Math.Max(0, _byPage[page].FindIndex(h => _wanted is { } w && w.Page == h.Page && w.Rects.SequenceEqual(h.Rects))));
                    else _view.SetHits(_byPage, _hits[_current]);
                }
                if (limitChanged || i % 10 == 9) ShowStatus($"搜尋中 {i + 1} / {count} 頁");
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException e)
        {
            if (_running != stop) return;
            ProblemLog.Report(ProblemStage.Search, e);
            ShowStatus("檔案讀不到，搜尋中斷。");
            _running = null;
            return;
        }
        _running = null;
        if (_hits.Count == 0) _status.Text = hasText ? "找不到。" : "這份文件沒有可搜尋的文字，可能是掃描檔。";
        else ShowStatus(null);
        if (_changed.Count == 0) return;
        var queued = _changed.ToArray();
        _changed.Clear();
        foreach (var page in queued)
        {
            if (stop.IsCancellationRequested || _running is not null || _query != query) return;
            await Reload(page);
        }
    }

    private bool UpdateLimit(int page, PageSearch found) =>
        found.Gaps.Contains(SearchGapReason.TooMany) ? _limitedPages.Add(page) : _limitedPages.Remove(page);

    private void ShowStatus(string? extra)
    {
        var place = _hits.Count == 0 ? "" : $"第 {_current + 1} / {_hits.Count} 筆";
        if (_limitedPages.Count > 0)
        {
            var pages = string.Join("、", _limitedPages.Order().Select(p => p + 1));
            place += $"\n第 {pages} 頁超過 {PdfDocument.MaxHitsPerPage} 筆，部分結果未列出。";
        }
        if (_hits.Count >= MaxHits) place += $"\n整份文件只列出前 {MaxHits} 筆。";
        _status.Text = extra is null ? place : place.Length == 0 ? extra : $"{place}\n{extra}";
    }

    public void Next(int step)
    {
        if (_hits.Count > 0) Go((_current + step + _hits.Count) % _hits.Count);
    }

    private void Go(int index)
    {
        _current = index;
        var hit = _hits[index];
        _list.SelectedIndex = index;
        _list.ScrollIntoView(index);
        _view.SetHits(_byPage, hit);
        _view.BringIntoView(hit.Page, hit.Rects[0]);
        ShowStatus(_running is null ? null : "搜尋中…");
    }

    /// <summary>A place that was found, with what was searched in yellow.</summary>
    public static TextBlock Shown(SearchHit hit)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines =
        [
            new Run(SafeText.Clean(hit.Snippet[..hit.MatchStart])),
            new Run(SafeText.Clean(hit.Snippet.Substring(hit.MatchStart, hit.MatchLength))) { FontWeight = FontWeight.Bold, Background = Look.Marker },
            new Run(SafeText.Clean(hit.Snippet[(hit.MatchStart + hit.MatchLength)..])),
        ];
        return text;
    }

    private static Control RowOf(SearchHit hit) => new StackPanel
    {
        Margin = new Thickness(-6, -2, -6, -2),
        Children = { new TextBlock { Text = $"第 {hit.Page + 1} 頁", Foreground = Look.QuietInk, FontSize = 12 }, Shown(hit) },
    };
}
