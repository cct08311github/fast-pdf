using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using FastPdf.Engine;
using FastPdf.Engine.Compare;

namespace FastPdf.App;

/// <summary>
/// Colours, icons and control styles. The pages are the subject, so everything around them is quiet slate;
/// marker yellow is the only bright colour and always means "this one": the open tab, the active marker.
/// </summary>
internal static class Look
{
    public static readonly IBrush Ink = Rgb(0x1C2834);
    public static readonly IBrush QuietInk = Rgb(0x55636F);
    public static readonly IBrush Chrome = Rgb(0xDCE2E8);
    public static readonly IBrush Bar = Rgb(0xF8FAFB);
    public static readonly IBrush Desk = Rgb(0xC5CDD5);
    public static readonly IBrush Problem = Rgb(0xB3261E);
    public static readonly IBrush Unread = Rgb(0x2F6FDE);
    public static readonly IBrush PageEdge = Rgb(0xA9B3BD);
    public static readonly IBrush Hover = Rgb(0xE6EBEF);
    public static readonly IBrush Marker = Rgb(0xFFDC4A);

    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI, Microsoft JhengHei UI, Microsoft JhengHei");

    // Icons are lines on a 20 x 20 grid.
    public const string OpenIcon = "M2.5,16 V4.5 H8 L10,6.5 H16.5 V9 M2.5,16 L5,9 H18.5 L16,16 Z";
    public const string SaveIcon = "M10,2.5 V12 M6,8.5 L10,12.5 L14,8.5 M3,13 V17 H17 V13";
    public const string PrintIcon = "M5.5,7 V2.5 H14.5 V7 M5.5,14 H2.5 V7 H17.5 V14 H14.5 M5.5,11.5 H14.5 V17.5 H5.5 Z";
    public const string MarkerIcon = "M12.5,3 L17,7.5 L9.5,14 H6 V10.5 Z M6,14 L4,16";
    public const string MinusIcon = "M4.5,10 H15.5";
    public const string PlusIcon = "M4.5,10 H15.5 M10,4.5 V15.5";
    public const string FitIcon = "M2.5,4 V16 M17.5,4 V16 M5.5,10 H14.5 M8,7.5 L5.5,10 L8,12.5 M12,7.5 L14.5,10 L12,12.5";
    public const string MoreIcon = "M4.5,10 H4.6 M10,10 H10.1 M15.5,10 H15.6";
    public const string CloseIcon = "M6,6 L14,14 M14,6 L6,14";

    public const string PanelIcon = "M3,4 H17 V16 H3 Z M8,4 V16";
    public const string TurnIcon = "M15.5,10.5 A5.5,5.5 0 1 1 10,5 H14.5 M12,2.5 L14.5,5 L12,7.5";
    public const string UndoIcon = "M4,8 H12 A4,4 0 0 1 12,16 H8 M7.5,4.5 L4,8 L7.5,11.5";
    public const string RedoIcon = "M16,8 H8 A4,4 0 0 0 8,16 H12 M12.5,4.5 L16,8 L12.5,11.5";
    public const string UnderlineIcon = "M6,3 V9 A4,4 0 0 0 14,9 V3 M4.5,17 H15.5";
    public const string StrikeIcon = "M3.5,10 H16.5 M13.5,6 C12.5,3.2 6.8,3.2 6.8,6.4 C6.8,8 8,9 10,9.6 M6.5,14 C7.5,16.8 13.5,16.8 13.5,13.4 C13.5,12.3 13,11.4 12,10.8";
    public const string NoteIcon = "M3.5,3.5 H16.5 V12 L12,16.5 H3.5 Z M16.5,12 H12 V16.5";
    public const string PagesIcon = "M6.5,2.5 H16 V14 H6.5 Z M3.5,6 V17.5 H12.5";
    public const string WordIcon = "M4,2.5 H12 L16.5,7 V17.5 H4 Z M12,2.5 V7 H16.5 M6.5,9.5 L8,14.5 L10.2,10.5 L12.4,14.5 L14,9.5";
    public const string EditIcon = "M3,4.5 H10 M6.5,4.5 V13 M4.5,13 H8.5 M17.5,8.5 L11.5,14.5 L10.5,17.5 L13.5,16.5 L19,11 Z";
    public const string SearchIcon = "M13.5,8.5 A5,5 0 1 1 3.5,8.5 A5,5 0 1 1 13.5,8.5 M12,12 L17,17";
    public const string SwapIcon = "M3,7 H16 M12.5,3.5 L16,7 L12.5,10.5 M17,13 H4 M7.5,9.5 L4,13 L7.5,16.5";
    public const string UpIcon = "M5,12.5 L10,7.5 L15,12.5";
    public const string DownIcon = "M5,7.5 L10,12.5 L15,7.5";
    public const string LeftIcon = "M12.5,5 L7.5,10 L12.5,15";
    public const string LaserIcon = "M3,17 L10,10 M12.5,7.5 A1.2,1.2 0 1 1 12.4,7.5 M12.5,2.5 V4 M17.5,7.5 H16 M16,4 L15,5";
    public const string EditPenIcon = "M13.5,3 L17,6.5 L7,16.5 L3,17 L3.5,13 Z M11.5,5 L15,8.5";
    public const string InboxIcon = "M3,11 L5.5,4 H14.5 L17,11 V16.5 H3 Z M3,11 H7.5 L8.5,13 H11.5 L12.5,11 H17";
    public const string RightIcon = "M7.5,5 L12.5,10 L7.5,15";

    public static string NameOf(AnnotationKind kind) => FastPdf.Engine.Markups.MarkupList.NameOf(kind);

    public static string NameOf(DifferenceKind kind) => kind switch
    {
        DifferenceKind.Added => "新增",
        DifferenceKind.Removed => "刪除",
        DifferenceKind.Moved => "搬移",
        _ => "修改",
    };

    public static Color ColorOf(DifferenceKind kind) => kind switch
    {
        DifferenceKind.Added => Color.FromRgb(0x1E, 0x8A, 0x4C),
        DifferenceKind.Removed => Color.FromRgb(0xC9, 0x3A, 0x3A),
        DifferenceKind.Moved => Color.FromRgb(0x2B, 0x6C, 0xB0),
        _ => Color.FromRgb(0xD9, 0x7A, 0x00),
    };

    public static IBrush Brush(PdfColor? color) => color is { } c ? new ImmutableSolidColorBrush(Color.FromRgb(c.R, c.G, c.B)) : Hover;

    private static ImmutableSolidColorBrush Rgb(uint value) => new(0xFF000000 | value);

    public static Control Icon(string data, double size = 18) => new Viewbox
    {
        Width = size, Height = size,
        Child = new Canvas
        {
            Width = 20, Height = 20,
            Children =
            {
                new Path
                {
                    Data = Geometry.Parse(data), Stroke = Ink, StrokeThickness = data == MoreIcon ? 2.6 : 1.5,
                    StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                },
            },
        },
    };

    /// <summary>An icon with an optional label, for a toolbar button.</summary>
    public static Control Face(string icon, TextBlock? label)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon(icon) } };
        if (label is not null) panel.Children.Add(label);
        return panel;
    }

    public static TextBlock Label(string text = "") =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Flat buttons: the background shows only under the pointer, or in marker yellow while switched on.</summary>
    public static IEnumerable<IStyle> Styles()
    {
        yield return new Style(x => x.OfType<Window>())
        {
            Setters =
            {
                new Setter(TemplatedControl.FontFamilyProperty, Font), new Setter(TemplatedControl.FontSizeProperty, 13.0),
                new Setter(TemplatedControl.ForegroundProperty, Ink), new Setter(TemplatedControl.BackgroundProperty, Bar),
            },
        };
        yield return new Style(x => x.Is<Button>().Class("bar"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(9, 0)),
                new Setter(Layoutable.HeightProperty, 34.0),
                new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)),
            },
        };
        yield return Background(x => x.Is<Button>().Class("bar").Class(":pointerover"), Hover);
        yield return Background(x => x.Is<Button>().Class("bar").Class(":disabled"), Brushes.Transparent);
        yield return new Style(x => x.Is<Button>().Class("bar").Class(":disabled")) { Setters = { new Setter(Visual.OpacityProperty, 0.4) } };
        yield return Background(x => x.OfType<ToggleButton>().Class("bar").Class(":checked"), Marker);
        yield return Background(x => x.OfType<ListBoxItem>().Class(":pointerover"), Hover);
        yield return Background(x => x.OfType<ListBoxItem>().Class(":selected"), Chrome);
        yield return Background(x => x.OfType<Button>().Class("quiet"), Hover);
        yield return Background(x => x.OfType<Button>().Class("quiet").Class(":pointerover"), Chrome);
        yield return Background(x => x.OfType<Button>().Class("primary"), Marker);
        yield return Background(x => x.OfType<Button>().Class("primary").Class(":pointerover"), Rgb(0xFFE57A));
        yield return Background(x => x.OfType<Button>().Class("primary").Class(":disabled"), Chrome);
    }

    private static Style Background(Func<Selector?, Selector> control, IBrush brush) =>
        new(x => control(x).Template().OfType<ContentPresenter>())
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, brush),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
                new Setter(ContentPresenter.BorderBrushProperty, Brushes.Transparent),
            },
        };
}
