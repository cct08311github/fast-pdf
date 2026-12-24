using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>One of the two documents that stand beside each other: its name, its pages and its scroll bars.</summary>
internal sealed class ComparePane : DockPanel
{
    private readonly string _role;
    private readonly TextBlock _name = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _page = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = Look.QuietInk, Margin = new Thickness(10, 0) };
    private readonly Button _change = new() { Classes = { "bar" }, Content = "換檔…" };
    private readonly Border _host = new() { Background = Look.Desk };
    private readonly ScrollBar _vertical = new() { Orientation = Orientation.Vertical, AllowAutoHide = false, SmallChange = 60 }, _horizontal = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false, SmallChange = 60 };
    private bool _syncing;

    public string? Path { get; private set; }
    public PdfDocument? Document { get; private set; }
    public PdfView? View { get; private set; }

    /// <summary>The user wants another file here.</summary>
    public event Action? FileWanted;

    /// <summary>The user touched this side. The other one follows it.</summary>
    public event Action? Touched;

    /// <summary>The pages moved, whoever did it.</summary>
    public event Action? Moved;

    public ComparePane(string role)
    {
        _role = role;
        var label = new Border
        {
            Background = Look.Chrome, CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 2), Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = role, FontSize = 12, FontWeight = FontWeight.SemiBold },
        };
        var head = new DockPanel { Height = 34, Background = Look.Bar };
        SetDock(label, Dock.Left);
        SetDock(_change, Dock.Right);
        SetDock(_page, Dock.Right);
        head.Children.AddRange([label, _change, _page, _name]);
        AutomationProperties.SetName(_change, $"更換{role}的檔案");
        _change.Click += (_, _) => FileWanted?.Invoke();

        SetDock(head, Dock.Top);
        SetDock(_horizontal, Dock.Bottom);
        SetDock(_vertical, Dock.Right);
        Children.AddRange([head, _horizontal, _vertical, _host]);
        _vertical.Scroll += (_, _) => FromBars();
        _horizontal.Scroll += (_, _) => FromBars();
        Show(null, null, null);
    }

    /// <summary>Puts a document here, or takes the old one away. Returns the old one, which the caller closes.</summary>
    public PdfDocument? Show(string? path, PdfDocument? document, Control? instead)
    {
        var old = Document;
        (Path, Document) = (path, document);
        View = document is null ? null : new PdfView(document);
        _name.Text = path is null ? "" : SafeText.FileName(path);
        ToolTip.SetTip(_name, path);
        _change.IsVisible = document is not null;
        _host.Child = View ?? instead;
        if (View is { } view)
        {
            AutomationProperties.SetName(view, _role);
            view.ViewChanged += OnMoved;
            view.SizeChanged += (_, _) => SyncBars();
            view.AddHandler(PointerWheelChangedEvent, (_, _) => Touched?.Invoke(), Avalonia.Interactivity.RoutingStrategies.Tunnel);
            view.Pressed += () => Touched?.Invoke();
            view.GotFocus += (_, _) => Touched?.Invoke();
        }
        SyncBars();
        return old;
    }

    private void OnMoved()
    {
        SyncBars();
        Moved?.Invoke();
    }

    private void SyncBars()
    {
        _vertical.IsVisible = _horizontal.IsVisible = View is not null;
        _page.Text = "";
        if (View is not { } view) return;
        _syncing = true;
        _vertical.Maximum = Math.Max(0, view.Content.Height - view.Bounds.Height);
        _vertical.ViewportSize = _vertical.LargeChange = Math.Max(1, view.Bounds.Height);
        _vertical.Value = view.Offset.Y;
        _horizontal.Maximum = Math.Max(0, view.Content.Width - view.Bounds.Width);
        _horizontal.ViewportSize = _horizontal.LargeChange = Math.Max(1, view.Bounds.Width);
        _horizontal.Value = view.Offset.X;
        // The bar keeps its place, so that both sides stay equally high.
        _horizontal.IsEnabled = _horizontal.Maximum > 0.5;
        _syncing = false;
        _page.Text = $"{view.CurrentPage + 1} / {Document!.PageCount} 頁";
    }

    private void FromBars()
    {
        if (_syncing || View is not { } view) return;
        Touched?.Invoke();
        view.ScrollTo(new Vector(_horizontal.Value, _vertical.Value));
    }
}
