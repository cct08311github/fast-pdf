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
        yield return Background(x => x.OfType<Button>().Class("primary"), Marker);
        yield return Background(x => x.OfType<Button>().Class("primary").Class(":pointerover"), Rgb(0xFFE57A));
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
