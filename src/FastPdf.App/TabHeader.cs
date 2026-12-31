using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace FastPdf.App;

/// <summary>One tab. The open tab's name looks as if a marker went over it.</summary>
internal sealed class TabHeader : Border
{
    private readonly TextBlock _name = new()
    {
        MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis, Padding = new Thickness(4, 1),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Border _stroke = new() { Height = 9, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 1) };
    private bool _selected;

    public event Action? Selected;
    public event Action? CloseRequested;

    public TabHeader(string path)
    {
        var close = new Button
        {
            Content = Look.Icon(Look.CloseIcon, 14), Classes = { "bar" }, Height = 22, Padding = new Thickness(4, 0),
            VerticalAlignment = VerticalAlignment.Center, Focusable = false,
        };
        Avalonia.Automation.AutomationProperties.SetName(close, "關閉頁籤");
        close.Click += (_, _) => CloseRequested?.Invoke();
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            Children = { new Panel { VerticalAlignment = VerticalAlignment.Center, Children = { _stroke, _name } }, close },
        };
        Padding = new Thickness(10, 0, 4, 0);
        Height = 34;
        CornerRadius = new CornerRadius(6, 6, 0, 0);
        ToolTip.SetTip(this, SafeText.Line(path));
        IsSelected = false;
    }

    public string Text
    {
        set
        {
            _name.Text = value;
            Avalonia.Automation.AutomationProperties.SetName(this, value);
        }
    }

    public bool IsSelected
    {
        get => _selected;
        set
        {
            _selected = value;
            Background = value ? Look.Bar : Brushes.Transparent;
            _stroke.Background = value ? Look.Marker : null;
            _name.Foreground = value ? Look.Ink : Look.QuietInk;
        }
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        if (!_selected) Background = Look.Hover;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!_selected) Background = Brushes.Transparent;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var button = e.GetCurrentPoint(this).Properties;
        if (button.IsMiddleButtonPressed) CloseRequested?.Invoke();
        else if (button.IsLeftButtonPressed) Selected?.Invoke();
    }
}
