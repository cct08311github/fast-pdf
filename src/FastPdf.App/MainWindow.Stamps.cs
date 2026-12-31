using Avalonia;
using Avalonia.Controls;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Stamps and signatures.</summary>
internal sealed partial class MainWindow
{
    private const string StampHint = "點一下要蓋的位置。蓋好後可以拖曳移動，或拉角落改變大小";

    private StampJob? _stamp;
    private readonly Button _again = new() { Classes = { "quiet" }, Content = "再蓋一次", Padding = new Thickness(12, 4), IsVisible = false };

    private async Task StampAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (await EditableAsync() is not { Document: { } document } tab) return;
        var store = StampStore.Load(StampStore.DefaultFolder);
        if (await new StampWindow(document, store).ShowDialog<StampJob?>(this) is not { } job) return;
        await UseStampAsync(tab, job);
    }

    public async Task UseStampAsync(DocTab tab, StampJob job)
    {
        if (job.Reach == StampReach.Seam)
        {
            await ChangeAsync(tab, async document =>
            {
                await document.LoadPageSizesAsync();
                await document.PlacePicturesAsync(Seam(job, document.PageSizes));
                return new PageChange(job.Pages[0], true);
            });
            Notify("已蓋上騎縫章。確認後請儲存，或另存新檔保留原檔。");
            return;
        }
        _stamp = job;
        SetTool(null);
        SetEditTool(EditTool.Stamp);
    }

    /// <summary>Puts the stamp with its middle where the user clicked, and lets the user move it.</summary>
    private async Task StampAtAsync(DocTab tab, int page, Point at)
    {
        if (_stamp is not { } job || tab is not { Document: { } document, View: { } view }) return;
        var area = new PageRect(at.X - job.Width / 2, at.Y - job.Height / 2, job.Width, job.Height);
        var pages = job.Reach == StampReach.SamePlace ? job.Pages : [page];
        await ChangeAsync(tab, async d =>
        {
            // The sizes of the other pages may still be on their way.
            if (pages.Count != 1 || pages[0] != page) await d.LoadPageSizesAsync();
            await d.PlacePicturesAsync([.. pages.Select(p => new PlacedPicture(p, OnPage(area, d.PageSizes[page], d.PageSizes[p]), job.Image))]);
            return new PageChange(pages[0], pages.Count > 1);
        });
        if (_current != tab || view.EditTool != EditTool.Stamp) return;
        SetEditTool(EditTool.Content);
        if (pages.Count > 1) Notify($"已蓋在 {pages.Count} 頁。確認後請儲存，或另存新檔保留原檔。");
        else if (pages[0] != page)
        {
            view.GoToPage(pages[0]);
            Notify($"已蓋在第 {pages[0] + 1} 頁。確認後請儲存，或另存新檔保留原檔。");
        }
        else if ((await document.GetContentAsync(page)).Images.LastOrDefault(i => Near(i.Bounds, area)) is { } placed && _current == tab && _editing is null) OpenImage(tab, placed);
    }

    /// <summary>
    /// The same place on a page of another size: as far from the nearest edges, so that a stamp near the bottom right
    /// corner is there on every page.
    /// </summary>
    internal static PageRect OnPage(PageRect area, PageSize from, PageSize to)
    {
        return area with { X = Move(area.X, area.Width, from.Width, to.Width), Y = Move(area.Y, area.Height, from.Height, to.Height) };

        static double Move(double start, double length, double before, double after)
        {
            if (Math.Abs(before - after) < 1) return start;
            var moved = start + length / 2 > before / 2 ? after - (before - start) : start;
            return Math.Clamp(moved, 0, Math.Max(0, after - length));
        }
    }

    /// <summary>
    /// Cuts a stamp into strips from left to right, one for the right edge of every page. A strip that is too narrow
    /// cannot be seen, so long documents get the whole stamp several times.
    /// </summary>
    internal static IReadOnlyList<PlacedPicture> Seam(StampJob job, IReadOnlyList<PageSize> sizes)
    {
        const double narrowest = 8.5;
        var most = Math.Max(2, (int)(job.Width / narrowest));
        var groups = (job.Pages.Count + most - 1) / most;
        var result = new List<PlacedPicture>();
        for (var group = 0; group < groups; group++)
        {
            var (first, end) = (job.Pages.Count * group / groups, job.Pages.Count * (group + 1) / groups);
            for (var i = first; i < end; i++)
            {
                var (left, right) = (job.Image.Width * (i - first) / (end - first), job.Image.Width * (i - first + 1) / (end - first));
                var strip = StampPictures.Part(job.Image, left, 0, right - left, job.Image.Height);
                var width = job.Width * strip.Width / job.Image.Width;
                var size = sizes[job.Pages[i]];
                result.Add(new PlacedPicture(job.Pages[i], new PageRect(size.Width - width, (size.Height - job.Height) / 2, width, job.Height), strip));
            }
        }
        return result;
    }
}
