using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Shows a document on the whole screen, for talking about it with others.</summary>
internal sealed partial class MeetingWindow : Window
{
    private const double BarRoom = 90;
    private static readonly (string Name, PdfColor Color)[] Colors = [("紅色", new(224, 40, 40)), ("藍色", new(30, 100, 220)), ("綠色", new(20, 150, 70)), ("黃色", new(255, 205, 0))];

    private readonly PdfDocument _document;
    private readonly Dictionary<MeetingTool, ToggleButton> _tools = [];
    private readonly ToggleButton _width, _dark;
    private readonly Button _back, _wipe;
    private readonly TextBlock _number = Look.Label();
    private readonly StackPanel _colors = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly List<(PdfColor Color, Border Ring)> _rings = [];
    private readonly Border _bar;
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(4) };

    public MeetingPage View { get; }

    public MeetingWindow(PdfDocument document, int page, int turns)
    {
        _document = document;
        View = new MeetingPage(document, page, turns);
        Title = "會議模式";
        Background = Brushes.Black;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        void Add(MeetingTool tool, string name, string icon, string tip)
        {
            var button = new ToggleButton { Classes = { "bar" }, Content = Look.Face(icon, Look.Label(name)), Focusable = false };
            Describe(button, name, tip);
            button.Click += (_, _) => View.Use(tool);
            _tools[tool] = button;
        }
        Add(MeetingTool.Laser, "雷射筆", Look.LaserIcon, "雷射筆（L）。點一下翻到下一頁");
        Add(MeetingTool.Lens, "放大鏡", Look.SearchIcon, "放大滑鼠旁邊的內容（M）");
        Add(MeetingTool.Pen, "畫筆", Look.EditPenIcon, "在頁面上畫（D）");
        foreach (var (name, color) in Colors)
        {
            var (swatch, ring) = Swatches.One(name, color);
            _rings.Add((color, ring));
            swatch.Focusable = false;
            swatch.Click += (_, _) =>
            {
                View.PenColor = color;
                View.Use(MeetingTool.Pen);
            };
            _colors.Children.Add(swatch);
        }
        _back = Plain(Look.UndoIcon, "擦掉最後一筆（Ctrl+Z）", View.TakeBack);
        _wipe = Plain(null, "擦掉這一頁畫的線條（E）", View.Wipe, "全部擦掉");
        _width = new ToggleButton { Classes = { "bar" }, Content = Look.Icon(Look.FitIcon), Focusable = false };
        Describe(_width, "符合寬度", "頁面和螢幕一樣寬，字比較大（W）");
        _width.Click += (_, _) => View.ToggleWidth();
        _dark = new ToggleButton { Classes = { "bar" }, Content = Look.Label("黑畫面"), Focusable = false };
        Describe(_dark, "黑畫面", "暫時不顯示內容（B）");
        _dark.Click += (_, _) => View.ToggleDark();
        var screen = Plain(null, "移到另一個螢幕（S）", NextScreen, "換螢幕");
        var end = Plain(null, "結束會議模式（Esc）", Close, "結束");
        _number.MinWidth = 64;
        _number.TextAlignment = TextAlignment.Center;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        row.Children.AddRange([Plain(Look.LeftIcon, "上一頁（←）", () => View.Step(-1)), _number, Plain(Look.RightIcon, "下一頁（→）", () => View.Step(1)),
            _tools[MeetingTool.Laser], _tools[MeetingTool.Lens], _tools[MeetingTool.Pen], _colors, _back, _wipe, _width, _dark, screen, end]);
        _bar = new Border
        {
            Background = Look.Bar, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 4), Child = row, Margin = new Thickness(0, 0, 0, 18),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
        };
        Content = new Panel { Children = { View, _bar } };

        View.Changed += Sync;
        ScalingChanged += (_, _) => View.Refresh();
        _hide.Tick += (_, _) =>
        {
            // Looks again later, because the pointer can leave the bar without coming near it again.
            if (_bar.IsPointerOver) return;
            _hide.Stop();
            _bar.IsVisible = false;
        };
        AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (e.GetPosition(this).Y < Bounds.Height - BarRoom) return;
            _bar.IsVisible = true;
            _hide.Stop();
            _hide.Start();
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            WindowState = WindowState.FullScreen;
            screen.IsVisible = Screens.ScreenCount > 1;
            _hide.Start();
            KeepAwake(true);
        };
        Closed += (_, _) =>
        {
            _hide.Stop();
            KeepAwake(false);
        };
        Sync();
    }

    private static void Describe(Control control, string name, string tip)
    {
        AutomationProperties.SetName(control, name);
        ToolTip.SetTip(control, tip);
    }

    private static Button Plain(string? icon, string tip, Action action, string? text = null)
    {
        var button = new Button { Classes = { "bar" }, Content = icon is null ? Look.Label(text!) : Look.Icon(icon), Focusable = false };
        Describe(button, text ?? tip, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private void Sync()
    {
        foreach (var (tool, button) in _tools) button.IsChecked = View.Tool == tool;
        foreach (var (color, ring) in _rings) ring.BorderBrush = color == View.PenColor ? Look.Ink : Brushes.Transparent;
        _colors.IsVisible = View.Tool == MeetingTool.Pen;
        _back.IsVisible = _wipe.IsVisible = View.HasStrokesHere;
        _width.IsChecked = View.FitsWidth;
        _dark.IsChecked = View.IsDark;
        _number.Text = $"{View.Page + 1} / {_document.PageCount}";
    }

    private void NextScreen()
    {
        var all = Screens.All;
        if (all.Count < 2) return;
        var now = Screens.ScreenFromWindow(this);
        var next = all[(all.ToList().FindIndex(s => s.Bounds == now?.Bounds) + 1) % all.Count];
        WindowState = WindowState.Normal;
        Position = next.Bounds.Position;
        WindowState = WindowState.FullScreen;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        Action? action = (e.KeyModifiers, e.Key) switch
        {
            (KeyModifiers.Control, Key.Z) => View.TakeBack,
            (not KeyModifiers.None, _) => null,
            // Presenters with buttons send the keys for pages, F5 and the full stop.
            (_, Key.Right or Key.PageDown or Key.Space or Key.Enter) => () => View.Step(1),
            (_, Key.Left or Key.PageUp or Key.Back) => () => View.Step(-1),
            (_, Key.Down) => () => View.Nudge(1),
            (_, Key.Up) => () => View.Nudge(-1),
            (_, Key.Home) => () => View.GoTo(0),
            (_, Key.End) => () => View.GoTo(_document.PageCount - 1),
            (_, Key.L) => () => View.Use(MeetingTool.Laser),
            (_, Key.M) => () => View.Use(MeetingTool.Lens),
            (_, Key.D) => () => View.Use(MeetingTool.Pen),
            (_, Key.E) => View.Wipe,
            (_, Key.W) => View.ToggleWidth,
            (_, Key.B or Key.OemPeriod) => View.ToggleDark,
            (_, Key.S) => NextScreen,
            (_, Key.Escape or Key.F5) => Close,
            _ => null,
        };
        if (action is null) return;
        action();
        e.Handled = true;
    }

    /// <summary>The screen must not go dark while people talk about a page.</summary>
    private static void KeepAwake(bool on)
    {
        const uint keep = 0x80000000, system = 1, display = 2;
        if (OperatingSystem.IsWindows()) _ = SetThreadExecutionState(on ? keep | system | display : keep);
    }

    [LibraryImport("kernel32")] private static partial uint SetThreadExecutionState(uint state);
}
