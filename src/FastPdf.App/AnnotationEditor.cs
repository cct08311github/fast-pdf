using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>What the user did in the editor. Color is null when it did not change.</summary>
internal sealed record EditorResult(string Text, PdfColor? Color, bool Delete);

/// <summary>A small card next to an annotation: its text, its color, and a delete button.</summary>
internal sealed class AnnotationEditor : Border
{
    public const double CardWidth = 270;

    private readonly TextBox? _text;
    private readonly string _original;
    private readonly PdfColor? _originalColor;
    private readonly List<(PdfColor Color, Border Ring)> _swatches = [];
    private PdfColor? _color;

    /// <summary>The user is done. The editor stays until its owner takes it away.</summary>
    public event Action<EditorResult>? Finished;
    public event Action? Cancelled;

    /// <param name="annotation">Null for a note that does not exist yet.</param>
    public AnnotationEditor(PdfAnnotation? annotation, PdfColor color)
    {
        _original = annotation?.Contents ?? "";
        _originalColor = _color = annotation is null ? color : annotation.Color;
        var editable = annotation is null || annotation.Own;

        Width = CardWidth;
        Background = Look.Bar;
        BorderBrush = Look.PageEdge;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12, 10);
        BoxShadow = BoxShadows.Parse("0 3 10 0 #40000000");
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;

        var kind = annotation?.Kind ?? AnnotationKind.Note;
        var author = SafeText.Line(annotation?.Author ?? "");
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = annotation is null ? "新的便利貼" : author.Length > 0 ? $"{Look.NameOf(kind)} · {author}" : Look.NameOf(kind),
            Foreground = Look.QuietInk, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (editable)
        {
            _text = new TextBox
            {
                Text = _original, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 68, MaxHeight = 180, MaxLength = PdfDocument.MaxContents,
                PlaceholderText = kind == AnnotationKind.Note ? "輸入筆記" : "加上筆記（可不填）", VerticalContentAlignment = VerticalAlignment.Top,
            };
            panel.Children.Add(_text);
            panel.Children.Add(Colors());
            Dispatcher.UIThread.Post(() => { _text.Focus(); _text.CaretIndex = _original.Length; });
        }
        else
        {
            if (_original.Length > 0)
                panel.Children.Add(new ScrollViewer { MaxHeight = 180, Content = new SelectableTextBlock { Text = _original, TextWrapping = TextWrapping.Wrap } });
            panel.Children.Add(new TextBlock { Text = "由其他軟體加上，只能檢視或刪除。", Foreground = Look.QuietInk, FontSize = 12 });
        }

        var buttons = new DockPanel();
        if (annotation is not null)
        {
            var delete = new Button { Classes = { "bar" }, Content = "刪除" };
            delete.Click += (_, _) => Finish(delete: true);
            DockPanel.SetDock(delete, Dock.Left);
            buttons.Children.Add(delete);
        }
        var done = new Button { Classes = { "primary" }, Content = "完成", MinWidth = 70, HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Center };
        done.Click += (_, _) => Finish(delete: false);
        buttons.Children.Add(done);
        panel.Children.Add(buttons);
        Child = panel;

        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) Cancelled?.Invoke();
            else if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.Control }) Finish(delete: false);
            else return;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private StackPanel Colors()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (name, color) in AppState.Palette)
        {
            var (button, ring) = Swatch(name, color);
            button.Click += (_, _) => { _color = color; MarkColor(); };
            _swatches.Add((color, ring));
            row.Children.Add(button);
        }
        MarkColor();
        return row;
    }

    /// <summary>A round color button. The ring shows which color is in use.</summary>
    public static (Button Button, Border Ring) Swatch(string name, PdfColor color)
    {
        var ring = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(2), Padding = new Thickness(2),
            Child = new Border { CornerRadius = new CornerRadius(9), Background = Look.Brush(color), BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1) },
        };
        var button = new Button { Classes = { "bar" }, Content = ring, Padding = new Thickness(2), Height = 30 };
        Avalonia.Automation.AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return (button, ring);
    }

    private void MarkColor()
    {
        foreach (var (color, ring) in _swatches) ring.BorderBrush = color == _color ? Look.Ink : Brushes.Transparent;
    }

    private void Finish(bool delete) => Finished?.Invoke(Result(delete));

    public EditorResult Result(bool delete = false) =>
        new((_text?.Text ?? _original).Replace("\r\n", "\n"), _color == _originalColor ? null : _color, delete);
}
