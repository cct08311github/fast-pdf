using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>What the user did in the editor. Color is null when it did not change.</summary>
internal sealed record EditorResult(string Text, PdfColor? Color);

/// <summary>The card of an annotation: its text, its color, and a delete button.</summary>
internal sealed class AnnotationEditor : Card
{
    private readonly TextBox? _text;
    private readonly string _original;
    private readonly PdfColor? _originalColor;
    private readonly Swatches? _colors;

    /// <param name="annotation">Null for a note that does not exist yet.</param>
    public AnnotationEditor(PdfAnnotation? annotation, PdfColor color) : base(270, TitleOf(annotation))
    {
        _original = annotation?.Contents ?? "";
        _originalColor = annotation is null ? color : annotation.Color;
        if (annotation is null || annotation.Own)
        {
            _text = new TextBox
            {
                Text = _original, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 68, MaxHeight = 180, MaxLength = PdfDocument.MaxContents,
                PlaceholderText = annotation is null or { Kind: AnnotationKind.Note } ? "輸入筆記" : "加上筆記（可不填）", VerticalContentAlignment = VerticalAlignment.Top,
            };
            Rows.Children.Add(_text);
            // The color of drawn lines is part of their drawing.
            if (annotation is not { Kind: AnnotationKind.Ink }) Rows.Children.Add(_colors = new Swatches(AppState.Palette, _originalColor));
            Start(_text);
        }
        else
        {
            if (_original.Length > 0)
                Rows.Children.Add(new ScrollViewer { MaxHeight = 180, Content = new SelectableTextBlock { Text = _original, TextWrapping = TextWrapping.Wrap } });
            Rows.Children.Add(Note("由其他軟體加上，只能檢視或刪除。"));
        }
        AddButtons(annotation is null ? null : "刪除");
    }

    private static string TitleOf(PdfAnnotation? annotation)
    {
        if (annotation is null) return "新的便利貼";
        var author = SafeText.Line(annotation.Author);
        return author.Length > 0 ? $"{Look.NameOf(annotation.Kind)} · {author}" : Look.NameOf(annotation.Kind);
    }

    public EditorResult Result() =>
        new((_text?.Text ?? _original).Replace("\r\n", "\n"), _colors is null || _colors.Chosen == _originalColor ? null : _colors.Chosen);
}
