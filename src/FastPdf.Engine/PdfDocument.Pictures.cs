namespace FastPdf.Engine;

/// <summary>A picture for a place on a page, in points from the top left of the page as it is shown.</summary>
public sealed record PlacedPicture(int Page, PageRect Area, WatermarkImage Image);

public sealed partial class PdfDocument
{
    /// <summary>Puts pictures on top of pages, as one change. Afterwards they are like any other picture of the page.</summary>
    public async Task PlacePicturesAsync(IReadOnlyList<PlacedPicture> pictures, CancellationToken ct = default)
    {
        if (pictures.Count == 0) throw new ArgumentException("No pictures.", nameof(pictures));
        if (!CanEditContent) throw new InvalidOperationException("這份 PDF 不允許修改內容。");
        await LoadPageSizesAsync(ct).ConfigureAwait(false);
        await RewriteAsync(pictures[0].Page, pictures.Any(p => p.Page != pictures[0].Page), (input, output) => Task.Run(() => File.Move(input, output)), _ =>
        {
            foreach (var group in pictures.GroupBy(p => p.Page))
                WithPage(group.Key, page =>
                {
                    var display = DisplayMatrix(page, group.Key);
                    foreach (var picture in group)
                    {
                        var area = picture.Area;
                        var obj = NewImage(_version.Doc, picture.Image, 1);
                        // A picture fills the square from 0 to 1, with its lower left corner at the start.
                        Native.FPDFPageObj_SetMatrix(obj, ToNative(new Affine(area.Width, 0, 0, -area.Height, area.X, area.Y + area.Height).Then(display)));
                        Native.FPDFPage_InsertObject(page, obj);
                    }
                    Generate(_version, page);
                    return true;
                });
        }, ct).ConfigureAwait(false);
    }
}
