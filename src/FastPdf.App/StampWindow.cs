using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>One page, the same place on several pages, or in parts over the edges of pages that lie on each other.</summary>
internal enum StampReach { One, SamePlace, Seam }

/// <summary>What to stamp. Sizes are in points, and pages count from 0.</summary>
internal sealed record StampJob(WatermarkImage Image, double Width, StampReach Reach, IReadOnlyList<int> Pages)
{
    public double Height => Width * Image.Height / Image.Width;
}

/// <summary>Lets the user choose one of the kept stamps and signatures, or make a new one.</summary>
internal sealed class StampWindow : ToolWindow
{
    private const double PointsPerCm = 72 / 2.54, DefaultWidth = 3.5;

    private sealed record Row(Stamp Stamp, WriteableBitmap? Picture);

    private readonly PdfDocument _document;
    private readonly StampStore _store;
    private readonly ObservableCollection<Row> _rows = [];
    private readonly ListBox _list;
    private readonly Slider _width = new() { Minimum = Stamp.Narrowest, Maximum = 12, TickFrequency = 0.1, IsSnapToTickEnabled = true, Margin = new Thickness(0, -8, 0, -8) };
    private readonly TextBlock _widthName = new();
    private readonly CheckBox _clear = new() { Content = "加入圖片時去掉紙張的底色", IsChecked = true };
    private readonly RadioButton _one = new() { Content = "在頁面上點一下要蓋的位置", IsChecked = true, GroupName = "reach" },
        _same = new() { Content = "點一下位置，蓋在多頁的相同位置", GroupName = "reach" },
        _seam = new() { Content = "騎縫章：分成幾份，直接蓋在各頁右側邊緣", GroupName = "reach" };
    private readonly TextBox _pages = new() { PlaceholderText = "哪些頁，例如 1-3, 5。留空就是全部頁面", MinHeight = 32, Margin = new Thickness(28, 0, 0, 0), IsEnabled = false };

    public StampWindow(PdfDocument document, StampStore store) : base("蓋印章或簽名", "蓋章")
    {
        _document = document;
        _store = store;
        Width = 660;
        Height = 600;
        _list = SidePanel.Rows<Row>(_rows, r => new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 14,
            Children =
            {
                new Border { Width = 96, Height = 60, Background = Brushes.White, Child = Smooth(new Image { Source = r.Picture, Stretch = Stretch.Uniform, Margin = new Thickness(3) }) },
                new TextBlock { Text = SafeText.Line(r.Stamp.Name), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280 },
            },
        });
        AutomationProperties.SetName(_list, "印章與簽名");
        AutomationProperties.SetName(_width, "寬度");
        AutomationProperties.SetName(_pages, "頁碼");
        _list.SelectionChanged += (_, _) => ShowWidth();
        _width.ValueChanged += (_, _) => _widthName.Text = $"寬度　{_width.Value:0.0} 公分";
        foreach (var way in new[] { _one, _same, _seam }) way.IsCheckedChanged += (_, _) => _pages.IsEnabled = _one.IsChecked != true;

        var side = new StackPanel
        {
            Spacing = 6, Width = 150, Margin = new Thickness(12, 0, 0, 0),
            Children = { Small("加入圖片…", () => _ = PickAsync()), Small("製作文字章…", () => _ = MakeAsync()), Small("移除", () => _ = RemoveAsync()) },
        };
        DockPanel.SetDock(side, Dock.Right);
        var help = new TextBlock
        {
            Text = "印章和簽名只存在這台電腦的個人資料夾。這是蓋上圖片，不是有法律效力的電子簽章，別人也能從 PDF 取出這張圖。",
            TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 0, 0, 10),
        };
        DockPanel.SetDock(help, Dock.Top);
        var options = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0), Children = { _clear, _widthName, _width, _one, _same, _seam, _pages } };
        DockPanel.SetDock(options, Dock.Bottom);
        var body = new DockPanel();
        if (store.IsReadOnly)
        {
            side.IsEnabled = _clear.IsEnabled = false;
            var warning = new TextBlock
            {
                Text = "部分印章無法讀取，清單已改為唯讀。仍可使用其餘印章，調整的寬度只適用於這次蓋章。",
                TextWrapping = TextWrapping.Wrap, Foreground = Look.Problem, Margin = new Thickness(0, 0, 0, 10),
            };
            DockPanel.SetDock(warning, Dock.Top);
            body.Children.Add(warning);
        }
        body.Children.AddRange([help, options, side, new Border { BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Background = Brushes.White, Child = _list }]);
        Build(body);
        foreach (var stamp in store.Stamps) _rows.Add(ToRow(stamp));
        if (_rows.Count > 0) _list.SelectedIndex = _rows.Count - 1;
        else Tell("先加入一張印章或簽名的照片、掃描圖，或製作文字章。");
        ShowWidth();
    }

    private Row ToRow(Stamp stamp)
    {
        try { return new Row(stamp, ToBitmap(_store.Picture(stamp))); }
        catch (InvalidOperationException e)
        {
            ProblemLog.Report(ProblemStage.Tool, e);
            return new Row(stamp with { Name = $"{stamp.Name}（圖片打不開）" }, null);
        }
    }

    public static Image Smooth(Image image)
    {
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        return image;
    }

    public static WriteableBitmap ToBitmap(WatermarkImage image)
    {
        var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        for (var y = 0; y < image.Height; y++) Marshal.Copy(image.Pixels, y * image.Width * 4, buffer.Address + y * buffer.RowBytes, image.Width * 4);
        return bitmap;
    }

    private Row? Chosen => _list.SelectedItem as Row;

    private void ShowWidth()
    {
        _width.IsEnabled = Chosen is not null;
        _width.Value = Chosen?.Stamp.Width ?? DefaultWidth;
        _widthName.Text = $"寬度　{_width.Value:0.0} 公分";
    }

    private async Task PickAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "選擇印章或簽名的圖片", FileTypeFilter = [new FilePickerFileType("圖片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp"] }],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) await AddAsync(path);
    }

    public async Task AddAsync(string path)
    {
        var clear = _clear.IsChecked == true;
        Tell("處理圖片中…");
        try
        {
            var image = await Task.Run(() =>
            {
                var read = Watermarks.ReadImage(path);
                return clear && !HasClearParts(read) ? StampPictures.WithoutPaper(read) : StampPictures.Trim(read);
            });
            Added(_store.Add(Path.GetFileNameWithoutExtension(path), DefaultWidth, image));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ProblemLog.Report(ProblemStage.Tool, e);
            Tell($"沒有加入。{Problems.Explain(e)}");
        }
    }

    private static bool HasClearParts(WatermarkImage image)
    {
        var clear = 0;
        for (var i = 3; i < image.Pixels.Length; i += 4)
            if (image.Pixels[i] < 128) clear++;
        return clear > image.Pixels.Length / 4 / 20;
    }

    private async Task MakeAsync()
    {
        if (await new StampTextWindow().ShowDialog<StampText?>(this) is not { } text) return;
        try { Added(_store.Add(string.Join(" ", text.Lines(DateTime.Today).Where(l => l.Length > 0)), DefaultWidth, text)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ProblemLog.Report(ProblemStage.Tool, e);
            Tell($"沒有加入。{Problems.Explain(e)}");
        }
    }

    private void Added(Stamp stamp)
    {
        _rows.Add(ToRow(stamp));
        _list.SelectedIndex = _rows.Count - 1;
        _list.ScrollIntoView(_rows[^1]);
        Tell("已加入，之後可以重複使用。");
    }

    private async Task RemoveAsync()
    {
        if (Chosen is not { } row || !await Dialogs.ConfirmAsync(this, "移除印章", $"要從清單移除「{SafeText.Line(row.Stamp.Name)}」嗎？已經蓋在 PDF 上的不受影響。", "移除", "取消")) return;
        try { _store.Remove(row.Stamp); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ProblemLog.Report(ProblemStage.Tool, e);
            Tell(Problems.Explain(e));
            return;
        }
        _rows.Remove(row);
    }

    protected override Task RunAsync(CancellationToken ct)
    {
        var reach = _seam.IsChecked == true ? StampReach.Seam : _same.IsChecked == true ? StampReach.SamePlace : StampReach.One;
        var pages = reach == StampReach.One ? [] : string.IsNullOrWhiteSpace(_pages.Text) ? [new PageRange(1, _document.PageCount)] : PageRanges.Parse(_pages.Text, _document.PageCount);
        if (Chosen is not { } row) Tell("請先選擇一個印章或簽名。");
        else if (pages is null) Tell($"頁碼看不懂，或超出 1 到 {_document.PageCount} 頁。");
        else
        {
            int[] list = [.. pages.SelectMany(r => Enumerable.Range(r.First - 1, r.Count)).Distinct().Order()];
            if (reach == StampReach.Seam && list.Length < 2) Tell("騎縫章至少要兩頁。");
            else
            {
                var image = _store.Picture(row.Stamp);
                if (!_store.IsReadOnly) _store.Resize(row.Stamp, _width.Value);
                Finish(new StampJob(image, _width.Value * PointsPerCm, reach, list));
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>Makes a stamp out of words.</summary>
internal sealed class StampTextWindow : ToolWindow
{
    private static readonly (string Name, PdfColor Color)[] Colors = [("紅色", new(200, 30, 30)), ("藍色", new(30, 70, 170)), ("黑色", new(20, 20, 20))];
    private static readonly string[] Dates = ["不加日期", "西元，例如 2026.12.24", "民國，例如 115.12.24"];

    private readonly RadioButton _box = new() { Content = "方框章", IsChecked = true, GroupName = "shape" }, _round = new() { Content = "圓形日期章", GroupName = "shape" };
    private readonly TextBox _first = new() { PlaceholderText = "例如 已核對", MaxLength = 20 }, _second = new() { PlaceholderText = "可以留空，例如姓名", MaxLength = 20 };
    private readonly ComboBox _date = new() { ItemsSource = Dates, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Swatches _colors = new(Colors, Colors[0].Color);
    private readonly Image _preview = StampWindow.Smooth(new Image { Height = 150, Stretch = Stretch.Uniform, Margin = new Thickness(10) });

    public StampTextWindow() : base("製作文字章", "加入清單")
    {
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        AutomationProperties.SetName(_first, "第一行文字");
        AutomationProperties.SetName(_second, "第二行文字");
        AutomationProperties.SetName(_date, "日期");
        Build(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Children = { _box, _round } },
                _first, _second, _date, _colors,
                new TextBlock { Text = "日期會在每次蓋章時自動換成當天。", Foreground = Look.QuietInk },
                new Border { Background = Brushes.White, BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = _preview },
            },
        });
        _first.TextChanged += (_, _) => Refresh();
        _second.TextChanged += (_, _) => Refresh();
        _date.SelectionChanged += (_, _) => Refresh();
        _colors.Changed += Refresh;
        _round.IsCheckedChanged += (_, _) =>
        {
            if (_round.IsChecked == true && _date.SelectedIndex == 0) _date.SelectedIndex = 1;
            Refresh();
        };
        Opened += (_, _) => _first.Focus();
        Refresh();
    }

    public StampText Current
    {
        get
        {
            var date = _date.SelectedIndex switch { 1 => "{date}", 2 => "{roc}", _ => "" };
            var (first, second) = (SafeText.Line(_first.Text ?? ""), SafeText.Line(_second.Text ?? ""));
            return new StampText(_round.IsChecked == true ? StampShape.Round : StampShape.Box, _colors.Chosen ?? Colors[0].Color, first, date, second);
        }
    }

    private void Refresh()
    {
        Tell("");
        try { _preview.Source = StampWindow.ToBitmap(StampPictures.Draw(Current, DateTime.Today)); }
        catch (InvalidOperationException e)
        {
            _preview.Source = null;
            if (_first.Text?.Length > 0) Tell(e.Message);
        }
    }

    protected override Task RunAsync(CancellationToken ct)
    {
        var text = Current;
        StampPictures.Draw(text, DateTime.Today);
        Finish(text);
        return Task.CompletedTask;
    }
}
