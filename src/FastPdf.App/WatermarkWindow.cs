using System.Globalization;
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

/// <summary>Pages count from 0. Picture is the one that was shown; the file at the path may be another one by now.</summary>
internal sealed record WatermarkChoice(WatermarkSettings Settings, IReadOnlyList<int> Pages, WatermarkImage? Picture = null);

/// <summary>Asks what a watermark should look like and shows it on a page.</summary>
internal sealed class WatermarkWindow : ToolWindow
{
    private static readonly (string Name, MarkPlace Place)[] Places =
        [("頁面中央", MarkPlace.Center), ("鋪滿整頁", MarkPlace.Tiled), ("左上角", MarkPlace.TopLeft), ("右上角", MarkPlace.TopRight), ("左下角", MarkPlace.BottomLeft), ("右下角", MarkPlace.BottomRight)];

    private static readonly (string Name, PdfColor Color)[] Colors =
        [("灰色", new(128, 128, 128)), ("黑色", new(0, 0, 0)), ("紅色", new(210, 30, 30)), ("藍色", new(30, 90, 190)), ("綠色", new(20, 130, 70)), ("橘色", new(230, 120, 20))];

    private readonly PdfDocument _document;
    private readonly RadioButton _useText = new() { Content = "文字", GroupName = "kind" }, _useImage = new() { Content = "圖片", GroupName = "kind" };
    private readonly TextBox _text = new() { PlaceholderText = "例如 機密、僅供內部參考", MaxLength = 100 };
    private readonly Button _pick = new() { Classes = { "quiet" }, Content = "選擇圖片…" };
    private readonly TextBlock _imageName = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.QuietInk };
    private readonly StackPanel _textRows, _imageRows;
    private readonly Slider _size, _opacity, _angle;
    private readonly ComboBox _place = new() { ItemsSource = Places.Select(p => p.Name).ToArray(), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _layer = new() { ItemsSource = new[] { "在內容上面", "在內容下面（掃描檔會看不到）" }, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly RadioButton _all = new() { Content = "全部頁面", IsChecked = true, GroupName = "pages" }, _some = new() { Content = "指定頁面", GroupName = "pages" };
    private readonly TextBox _pages = new() { PlaceholderText = "例如 1-3, 5, 8-", MinHeight = 32, Margin = new Thickness(28, 0, 0, 0) };
    private readonly Swatches _colors;
    private readonly Preview _preview;
    private string _imagePath;
    private WatermarkImage? _image;
    private string? _imageHash;
    private bool _ready;

    /// <param name="choosePages">False when only the look matters, because the pages are chosen elsewhere.</param>
    public WatermarkWindow(PdfDocument document, int page, WatermarkSettings start, bool choosePages) : base("浮水印", choosePages ? "加上浮水印" : "使用這個浮水印")
    {
        _document = document;
        Width = 820;
        Height = 690;
        _imagePath = start.ImagePath;
        MayGo = _imagePath.Length == 0;
        _text.Text = start.Text;
        (_useImage.IsChecked, _useText.IsChecked) = (start.UseImage, !start.UseImage);
        _colors = new Swatches(Colors, start.Color);
        _place.SelectedIndex = Array.FindIndex(Places, p => p.Place == start.Place);
        _layer.SelectedIndex = start.Under ? 1 : 0;
        AutomationProperties.SetName(_text, "浮水印文字");
        AutomationProperties.SetName(_place, "位置");
        AutomationProperties.SetName(_layer, "上下順序");

        _textRows = new StackPanel { Spacing = 8, Children = { _text, _colors } };
        DockPanel.SetDock(_pick, Dock.Left);
        _imageName.Margin = new Thickness(10, 0, 0, 0);
        _imageRows = new StackPanel { Children = { new DockPanel { Children = { _pick, _imageName } } } };
        var options = new StackPanel { Spacing = 8, Width = 300, Margin = new Thickness(0, 0, 8, 0) };
        options.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Children = { _useText, _useImage } });
        options.Children.Add(_textRows);
        options.Children.Add(_imageRows);
        _size = Add("大小（佔頁面寬度）", 5, 100, start.Size * 100, "%");
        _opacity = Add("濃淡", 5, 100, start.Opacity * 100, "%");
        _angle = Add("傾斜", -90, 90, start.Angle, "°");
        options.Children.Add(Named("位置", _place));
        options.Children.Add(Named("上下順序", _layer));
        if (choosePages)
        {
            options.Children.Add(new TextBlock { Text = "要加在哪些頁", Margin = new Thickness(0, 6, 0, 0) });
            options.Children.AddRange([_all, _some, _pages]);
        }

        _preview = new Preview(document, page);
        var body = new DockPanel();
        var scroll = new ScrollViewer { Content = options, Margin = new Thickness(0, 0, 14, 0) };
        DockPanel.SetDock(scroll, Dock.Left);
        body.Children.AddRange([scroll, new Border { Background = Look.Desk, CornerRadius = new CornerRadius(4), ClipToBounds = true, Padding = new Thickness(14), Child = _preview }]);
        Build(body);

        _useText.IsCheckedChanged += (_, _) => Refresh();
        _text.TextChanged += (_, _) => Refresh();
        _colors.Changed += Refresh;
        _place.SelectionChanged += (_, _) => Refresh();
        _layer.SelectionChanged += (_, _) => Refresh();
        _pages.TextChanged += (_, _) => { if (_pages.Text?.Length > 0) _some.IsChecked = true; };
        _pick.Click += async (_, _) => await PickAsync();
        Opened += async (_, _) =>
        {
            _ready = true;
            Refresh();
            _text.Focus();
            if (_imagePath.Length == 0) return;
            await (_loading = LoadImageAsync(_imagePath));
            Refresh();
        };

        Slider Add(string name, double from, double to, double value, string unit)
        {
            var slider = new Slider { Minimum = from, Maximum = to, Value = value, TickFrequency = 5, IsSnapToTickEnabled = true, Margin = new Thickness(0, -8, 0, -8) };
            AutomationProperties.SetName(slider, name);
            var label = new TextBlock { Text = $"{name}　{value:0}{unit}" };
            slider.ValueChanged += (_, _) => { label.Text = $"{name}　{slider.Value:0}{unit}"; Refresh(); };
            options.Children.Add(new StackPanel { Children = { label, slider } });
            return slider;
        }
    }

    private static DockPanel Named(string name, Control control)
    {
        var label = new TextBlock { Text = name, Width = 70, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(label, Dock.Left);
        return new DockPanel { Children = { label, control } };
    }

    private WatermarkSettings Current => new(_useImage.IsChecked == true, SafeText.Line(_text.Text ?? ""), _imagePath, _size.Value / 100, _opacity.Value / 100, _angle.Value,
        _colors.Chosen ?? Colors[0].Color, Places[Math.Max(0, _place.SelectedIndex)].Place, _layer.SelectedIndex == 1)
        { ImageHash = _useImage.IsChecked == true ? _imageHash : null };

    private void Refresh()
    {
        if (!_ready) return;
        var settings = Current;
        (_textRows.IsVisible, _imageRows.IsVisible) = (!settings.UseImage, settings.UseImage);
        _imageName.Text = _imagePath.Length == 0 ? "還沒選擇" : SafeText.FileName(_imagePath);
        ToolTip.SetTip(_imageName, _imagePath);
        Tell("");
        if (settings.Problem is not null || settings.UseImage && _image is null)
        {
            _preview.Show(null, false);
            return;
        }
        try { _preview.Show(Watermarks.Prepare(settings, _image), settings.Under); }
        catch (InvalidOperationException e) { Tell(e.Message); }
    }

    private async Task PickAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "選擇浮水印圖片", FileTypeFilter = [new FilePickerFileType("圖片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        var loading = LoadImageAsync(path);
        _loading = loading;
        var problem = await loading;
        Refresh();
        if (problem is not null) Tell(problem);
    }

    private Task _loading = Task.CompletedTask;

    /// <summary>Returns what went wrong, if anything.</summary>
    private async Task<string?> LoadImageAsync(string path)
    {
        // A click while loading must not accept a replacement before the preview appears.
        MayGo = _pick.IsEnabled = false;
        try
        {
            (_image, _imageHash) = await Task.Run(() => Watermarks.ReadWatermark(path));
            _imagePath = path;
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // The picture of the last time may be gone.
            ProblemLog.Report(ProblemStage.Tool, e);
            _image = null;
            _imageHash = null;
            _imagePath = "";
            return Problems.Explain(e);
        }
        finally { MayGo = _pick.IsEnabled = true; }
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        // The picture that was chosen last counts, also when it is not read yet.
        await _loading;
        ct.ThrowIfCancellationRequested();
        var settings = Current;
        var ranges = _some.IsChecked == true ? PageRanges.Parse(_pages.Text ?? "", _document.PageCount) : [new PageRange(1, _document.PageCount)];
        if (settings.Problem is { } problem) Tell(problem);
        else if (ranges is null) Tell($"頁碼看不懂，或超出 1 到 {_document.PageCount} 頁。");
        else Finish(new WatermarkChoice(settings, [.. ranges.SelectMany(r => Enumerable.Range(r.First - 1, r.Count)).Distinct()], settings.UseImage ? _image : null));
    }

    /// <summary>A page with the marks drawn over it, in the same places as in the file.</summary>
    private sealed class Preview : Control
    {
        private readonly PageSize _size;
        private WriteableBitmap? _page;
        private IReadOnlyList<WatermarkMark> _marks = [];
        private readonly Dictionary<WatermarkImage, WriteableBitmap> _pictures = [];
        private bool _under;

        public Preview(PdfDocument document, int page)
        {
            _size = document.PageSizes[page];
            _ = LoadAsync(document, page);
        }

        private async Task LoadAsync(PdfDocument document, int page)
        {
            var scale = 1000 / Math.Max(_size.Width, _size.Height);
            int width = Math.Max(1, (int)(_size.Width * scale)), height = Math.Max(1, (int)(_size.Height * scale));
            var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            try
            {
                using (var buffer = bitmap.Lock())
                    await document.RenderAsync(page, new RenderArea(width, height, 0, 0, width, height), buffer.Address, buffer.RowBytes, PdfPriority.Visible);
                _page = bitmap;
                InvalidateVisual();
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException) { bitmap.Dispose(); }
        }

        public void Show(Func<PageSize, IReadOnlyList<WatermarkMark>>? layout, bool under)
        {
            (_marks, _under) = (layout?.Invoke(_size) ?? [], under);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            var scale = Math.Min(Bounds.Width / _size.Width, Bounds.Height / _size.Height);
            if (!(scale > 0)) return;
            var area = new Rect((Bounds.Width - _size.Width * scale) / 2, (Bounds.Height - _size.Height * scale) / 2, _size.Width * scale, _size.Height * scale);
            context.FillRectangle(Brushes.White, area);
            using (context.PushClip(area))
            {
                if (!_under) DrawPage(context, area, BitmapBlendingMode.SourceOver);
                foreach (var mark in _marks)
                    using (context.PushTransform(Matrix.CreateRotation(-mark.Angle * Math.PI / 180) * Matrix.CreateTranslation(area.X + mark.X * scale, area.Y + mark.Y * scale)))
                    using (context.PushOpacity(mark.Opacity)) DrawMark(context, mark, scale);
                // White paper lets everything through, so this looks as if the mark were behind the page.
                if (_under) DrawPage(context, area, BitmapBlendingMode.Multiply);
            }
            context.DrawRectangle(null, new Pen(Look.PageEdge), area);
        }

        private void DrawPage(DrawingContext context, Rect area, BitmapBlendingMode mode)
        {
            if (_page is null) return;
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality, BitmapBlendingMode = mode }))
                context.DrawImage(_page, new Rect(_page.Size), area);
        }

        private void DrawMark(DrawingContext context, WatermarkMark mark, double scale)
        {
            if (mark.Image is { } image)
            {
                var (width, height) = (mark.Size * scale, mark.Size * image.Height / image.Width * scale);
                var picture = PictureOf(image);
                context.DrawImage(picture, new Rect(picture.Size), new Rect(0, -height, width, height));
                return;
            }
            var x = 0.0;
            foreach (var run in mark.Text)
            {
                var typeface = new Typeface(new FontFamily(Fonts.FamilyOf(run)), FontStyle.Normal, FontWeight.Bold);
                var text = new FormattedText(run.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, mark.Size * scale, Look.Brush(mark.Color));
                context.DrawText(text, new Point(x, -text.Baseline));
                x += run.Width * mark.Size * scale;
            }
        }

        private WriteableBitmap PictureOf(WatermarkImage image)
        {
            if (_pictures.TryGetValue(image, out var known)) return known;
            return _pictures[image] = StampWindow.ToBitmap(image);
        }
    }
}
