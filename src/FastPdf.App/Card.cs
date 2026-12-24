using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>A small card next to something on a page. It stays until its owner takes it away.</summary>
internal abstract class Card : Border
{
    /// <summary>The user is done, and what the card holds should be kept.</summary>
    public event Action? Done;
    public event Action? Cancelled;

    /// <summary>The user wants to delete what the card is about.</summary>
    public event Action? Removed;

    protected StackPanel Rows { get; } = new() { Spacing = 8 };

    protected Card(double width, string title)
    {
        Width = width;
        Background = Look.Bar;
        BorderBrush = Look.PageEdge;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12, 10);
        BoxShadow = BoxShadows.Parse("0 3 10 0 #40000000");
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Rows.Children.Add(Note(title));
        Child = Rows;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) Cancelled?.Invoke();
            else if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.Control } || e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None } && EnterEnds) Done?.Invoke();
            else return;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>Whether Enter alone ends the work. An input method takes the Enter that ends a word first.</summary>
    protected virtual bool EnterEnds => false;

    protected static TextBlock Note(string text) => new() { Text = text, Foreground = Look.QuietInk, FontSize = 12, TextWrapping = TextWrapping.Wrap };

    /// <summary>The bottom row: delete on the left when there is something to delete, done on the right.</summary>
    protected void AddButtons(string? remove, bool done = true)
    {
        var row = new DockPanel();
        if (remove is not null)
        {
            var button = new Button { Classes = { "bar" }, Content = remove };
            button.Click += (_, _) => Removed?.Invoke();
            DockPanel.SetDock(button, Dock.Left);
            row.Children.Add(button);
        }
        var end = new Button { Classes = { "primary" }, Content = done ? "完成" : "關閉", MinWidth = 70, HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Center };
        end.Click += (_, _) => Done?.Invoke();
        row.Children.Add(end);
        Rows.Children.Add(row);
    }

    protected static void Start(TextBox box, bool all = false) => Dispatcher.UIThread.Post(() =>
    {
        box.Focus();
        if (all) box.SelectAll();
        else box.CaretIndex = box.Text?.Length ?? 0;
    });
}

/// <summary>A row of round color buttons. The ring shows which color is in use.</summary>
internal sealed class Swatches : StackPanel
{
    private readonly List<(PdfColor Color, Border Ring)> _rings = [];

    public PdfColor? Chosen { get; private set; }
    public event Action? Changed;

    public Swatches(IEnumerable<(string Name, PdfColor Color)> colors, PdfColor? chosen)
    {
        Orientation = Orientation.Horizontal;
        Spacing = 6;
        foreach (var (name, color) in colors)
        {
            var (button, ring) = One(name, color);
            button.Click += (_, _) => { Choose(color); Changed?.Invoke(); };
            _rings.Add((color, ring));
            Children.Add(button);
        }
        Choose(chosen);
    }

    private void Choose(PdfColor? color)
    {
        Chosen = color;
        foreach (var (own, ring) in _rings) ring.BorderBrush = own == color ? Look.Ink : Brushes.Transparent;
    }

    /// <summary>A round color button.</summary>
    public static (Button Button, Border Ring) One(string name, PdfColor color)
    {
        var ring = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(2), Padding = new Thickness(2),
            Child = new Border { CornerRadius = new CornerRadius(9), Background = Look.Brush(color), BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1) },
        };
        var button = new Button { Classes = { "bar" }, Content = ring, Padding = new Thickness(2), Height = 30 };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return (button, ring);
    }
}

/// <summary>Changes the words of a line that belongs to the page.</summary>
internal sealed class LineCard : Card
{
    private readonly TextBox _text;

    public LineCard(string text, double width) : base(Math.Clamp(width + 26, 340, 640), "修改這一行的文字")
    {
        _text = new TextBox { Text = text, TextWrapping = TextWrapping.Wrap, MaxHeight = 160, MaxLength = 4000 };
        AutomationProperties.SetName(_text, "這一行的文字");
        Rows.Children.Add(_text);
        Rows.Children.Add(Note("其他行不會重新排列，字數差太多時請留意右側。"));
        AddButtons("刪除整行");
        Start(_text);
    }

    protected override bool EnterEnds => true;
    public string Text => (_text.Text ?? "").ReplaceLineEndings(" ");
}

/// <summary>Says what can be done with a picture.</summary>
internal sealed class ImageCard : Card
{
    public ImageCard() : base(250, "圖片：拖曳可以移動，拖曳四個角可以改變大小。") => AddButtons("刪除圖片", done: false);
}

/// <summary>Text that the user puts on a page: the words, their size and their color.</summary>
internal sealed class PlacedCard : Card
{
    public static IReadOnlyList<(string Name, PdfColor Color)> Palette { get; } =
    [
        ("黑色", new(0, 0, 0)), ("灰色", new(110, 110, 110)), ("紅色", new(200, 30, 30)), ("藍色", new(25, 80, 180)), ("綠色", new(20, 120, 60)), ("白色", new(255, 255, 255)),
    ];

    private readonly TextBox _text;
    private readonly NumericUpDown _size;
    private readonly ToggleButton _bold;
    private readonly Swatches _colors;
    private readonly PdfColor _color;

    /// <summary>The text, the size, the color or the weight changed.</summary>
    public event Action? Edited;

    public PlacedCard(PlacedText item, bool isNew) : base(300, item.Cover is null ? "頁面上的文字" : "遮蓋後重打的文字")
    {
        _color = item.Color;
        _text = new TextBox
        {
            Text = item.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, MaxHeight = 200, MaxLength = 10_000,
            PlaceholderText = item.Cover is null ? "輸入文字" : "輸入新的文字（不填就只遮蓋）", VerticalContentAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetName(_text, "文字");
        _size = new NumericUpDown { Value = (decimal)Math.Round(item.Size, 1), Minimum = 4, Maximum = 200, Increment = 1, FormatString = "0.#", Width = 120 };
        AutomationProperties.SetName(_size, "字級");
        _bold = new ToggleButton { Classes = { "bar" }, Content = new TextBlock { Text = "粗體", FontWeight = FontWeight.Bold }, IsChecked = item.Bold };
        _colors = new Swatches(Palette, Palette.Any(p => p.Color == item.Color) ? item.Color : null);
        Rows.Children.Add(_text);
        Rows.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Look.Label("字級"), _size, _bold } });
        Rows.Children.Add(_colors);
        if (item.Cover is not null) Rows.Children.Add(Note("底下的原文仍留在檔案裡，不能用來隱藏機密。"));
        AddButtons(isNew ? null : "刪除");
        _text.TextChanged += (_, _) => Edited?.Invoke();
        _size.ValueChanged += (_, _) => Edited?.Invoke();
        _bold.IsCheckedChanged += (_, _) => Edited?.Invoke();
        _colors.Changed += () => Edited?.Invoke();
        Start(_text, all: isNew);
    }

    /// <summary>The item with what the card holds now. Its place stays as it is.</summary>
    public PlacedText Apply(PlacedText item) => item with
    {
        Text = (_text.Text ?? "").ReplaceLineEndings("\n"), Size = (double)(_size.Value ?? (decimal)item.Size), Color = _colors.Chosen ?? _color, Bold = _bold.IsChecked == true,
    };
}

/// <summary>Types into a field of a form, right where the field is.</summary>
internal sealed class FieldBox : TextBox
{
    public event Action? Done;
    public event Action? Cancelled;

    /// <summary>The user went on to the next field (1) or back to the one before (-1).</summary>
    public event Action<int>? Moved;

    protected override Type StyleKeyOverride => typeof(TextBox);

    public FieldBox(FormField field, Rect place, double zoom)
    {
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Text = field.Value.ReplaceLineEndings("\n");
        AcceptsReturn = field.Multiline;
        TextWrapping = field.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap;
        if (field.Password) PasswordChar = '●';
        Width = Math.Max(place.Width, 60);
        MinHeight = 0;
        Height = Math.Max(place.Height, 24);
        FontSize = field.Multiline ? Math.Clamp(12 * zoom, 11, 40) : Math.Clamp(Math.Max(place.Height, 24) * 0.55, 11, 40);
        Padding = new Thickness(3, 1);
        MaxLength = PdfDocument.MaxContents;
        VerticalContentAlignment = field.Multiline ? VerticalAlignment.Top : VerticalAlignment.Center;
        AutomationProperties.SetName(this, field.Name);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) Cancelled?.Invoke();
            else if (e.Key == Key.Tab) Moved?.Invoke(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            else if (e.Key == Key.Enter && (!field.Multiline || e.KeyModifiers == KeyModifiers.Control)) Done?.Invoke();
            else return;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Dispatcher.UIThread.Post(() => { Focus(); SelectAll(); });
    }
}
