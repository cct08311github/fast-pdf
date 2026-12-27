using System.Runtime.InteropServices;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static async Task<uint[]> Render(PdfDocument doc, int page, RenderArea? part = null, bool printer = false)
    {
        var size = doc.PageSizes[page];
        var area = part ?? new RenderArea((int)size.Width, (int)size.Height, 0, 0, (int)size.Width, (int)size.Height);
        var pixels = new uint[area.Width * area.Height];
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { await doc.RenderAsync(page, area, pin.AddrOfPinnedObject(), area.Width * 4, PdfPriority.Visible, printer); }
        finally { pin.Free(); }
        return pixels;
    }

    private static int Yellow(uint[] pixels) => pixels.Count(p => (p >> 16 & 255) > 200 && (p >> 8 & 255) > 180 && (p & 255) < 100);

    [Fact]
    public async Task Opens_and_reads_every_page_size()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("big.pdf"));
        Assert.Equal(300, doc.PageCount);
        await doc.LoadPageSizesAsync();
        Assert.All(doc.PageSizes, s => Assert.True(s.Width > 100 && s.Height > 100));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_part_of_a_page_matches_the_same_part_of_the_whole_page()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("A.pdf"));
        var whole = await Render(doc, 0);
        var part = await Render(doc, 0, new RenderArea(595, 842, 50, 60, 200, 100));
        Assert.Contains(part, p => (p & 0xFFFFFF) != 0xFFFFFF);
        var different = 0;
        for (var y = 0; y < 100; y++)
            for (var x = 0; x < 200; x++)
                if ((whole[(y + 60) * 595 + x + 50] & 0xFFFFFF) != (part[y * 200 + x] & 0xFFFFFF)) different++;
        Assert.InRange(different, 0, 40);
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Highlight_survives_saving_and_shows_on_screen_and_on_paper(bool printer)
    {
        var doc = await PdfDocument.OpenAsync(Fixture("A.pdf"));
        Assert.Equal(0, Yellow(await Render(doc, 0, printer: printer)));
        var range = await doc.SelectTextAsync(0, (80, 78), (250, 78));
        Assert.NotNull(range);
        Assert.All(range.Rects, r => Assert.InRange(r.Y, 60, 90));
        await doc.AddMarkupAsync(range, AnnotationKind.Highlight, new PdfColor(255, 230, 60), "測試");
        Assert.True(doc.IsModified);

        var saved = Path.Combine(_dir, "saved.pdf");
        await doc.SaveAsAsync(saved, overwrite: false);
        Assert.False(doc.IsModified);
        await doc.CloseAsync();
        Assert.Single(Directory.GetFiles(_dir));

        var again = await PdfDocument.OpenAsync(saved);
        Assert.Single((await again.GetItemsAsync(0)).Annotations);
        Assert.True(Yellow(await Render(again, 0, printer: printer)) > 500);
        await again.CloseAsync();
    }

    [Fact]
    public async Task Saving_never_replaces_an_existing_file()
    {
        var target = Path.Combine(_dir, "keep.pdf");
        File.WriteAllText(target, "keep");
        var doc = await PdfDocument.OpenAsync(Fixture("A.pdf"));
        await Assert.ThrowsAsync<IOException>(() => doc.SaveAsAsync(target, overwrite: false));
        Assert.Equal("keep", File.ReadAllText(target));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Form_field_contents_are_drawn()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("A.pdf"));
        Assert.True(doc.HasForm);
        // The field "init" is at 72,600 with size 200x20, from the bottom of an 842-point page.
        var field = await Render(doc, 0, new RenderArea(595, 842, 75, 225, 40, 14));
        Assert.Contains(field, p => (p & 255) < 100);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Password_and_permissions_are_respected()
    {
        var e = await Assert.ThrowsAsync<PdfOpenException>(() => PdfDocument.OpenAsync(Fixture("E_enc_user.pdf")));
        Assert.Equal(OpenError.Password, e.Error);
        e = await Assert.ThrowsAsync<PdfOpenException>(() => PdfDocument.OpenAsync(Fixture("E_enc_user.pdf"), "wrong"));
        Assert.Equal(OpenError.Password, e.Error);

        var doc = await PdfDocument.OpenAsync(Fixture("E_enc_user.pdf"), "usr");
        Assert.True(doc.IsEncrypted);
        var saved = Path.Combine(_dir, "enc.pdf");
        await doc.SaveAsAsync(saved, overwrite: false);
        await doc.CloseAsync();
        await Assert.ThrowsAsync<PdfOpenException>(() => PdfDocument.OpenAsync(saved));

        var locked = await PdfDocument.OpenAsync(Fixture("E_enc.pdf"));
        Assert.False(locked.CanPrint);
        Assert.False(locked.CanAnnotate);
        await locked.CloseAsync();
        var owner = await PdfDocument.OpenAsync(Fixture("E_enc.pdf"), "own");
        Assert.True(owner.CanPrint && owner.CanAnnotate);
        await owner.CloseAsync();
    }

    [Fact]
    public async Task Signed_file_is_recognised()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("S_signed.pdf"));
        Assert.True(doc.IsSigned);
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("this is not a pdf")]
    public async Task Bad_file_gives_a_clear_error(string content)
    {
        var path = Path.Combine(_dir, "bad.pdf");
        File.WriteAllText(path, content);
        var e = await Assert.ThrowsAsync<PdfOpenException>(() => PdfDocument.OpenAsync(path));
        Assert.Equal(OpenError.Format, e.Error);
    }

    [Fact]
    public async Task Missing_file_gives_a_file_error()
    {
        var e = await Assert.ThrowsAsync<PdfOpenException>(() => PdfDocument.OpenAsync(Path.Combine(_dir, "none.pdf")));
        Assert.Equal(OpenError.File, e.Error);
    }

    [Fact]
    public async Task Fully_read_file_is_released_and_still_works()
    {
        var path = Path.Combine(_dir, "big.pdf");
        File.Copy(Fixture("big.pdf"), path);
        var doc = await PdfDocument.OpenAsync(path);
        var source = Assert.IsType<ChunkedFileSource>(doc.Source);
        await source.Prefetch;
        Assert.True(source.FullyCached);
        Assert.False(source.HoldsFileOpen);
        File.Delete(path);
        Assert.Contains(await Render(doc, 299), p => (p & 0xFFFFFF) != 0xFFFFFF);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Cancelled_and_low_priority_renders_do_not_break_the_queue()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("big.pdf"));
        var area = new RenderArea(1190, 1684, 0, 0, 1190, 1684);
        var pixels = GC.AllocateArray<uint>(area.Width * area.Height, pinned: true);
        using var stop = new CancellationTokenSource();
        try
        {
            // Queue and cancel on the worker so even the first page cannot finish before cancellation.
            var low = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
            {
                var tasks = Enumerable.Range(0, 20).Select(RenderNeighbor).ToArray();
                stop.Cancel();
                return tasks;
            });
            var visible = Render(doc, 100);
            await Task.WhenAll(low.Select((task, i) => i % 2 == 0
                ? Assert.ThrowsAnyAsync<OperationCanceledException>(() => task)
                : task).Append(visible));
        }
        finally { await doc.CloseAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Render(doc, 0));

        async Task RenderNeighbor(int page)
        {
            var address = Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0);
            try
            {
                await doc.RenderAsync(page, area, address, area.Width * 4, PdfPriority.Neighbor,
                    ct: page % 2 == 0 ? stop.Token : default);
            }
            // Pinning prevents moves, but the queued native pointer does not keep the array alive.
            finally { GC.KeepAlive(pixels); }
        }
    }

    [Fact]
    public async Task Threads_reading_the_same_block_never_fail()
    {
        var path = Fixture("A.pdf");
        var expected = File.ReadAllBytes(path);
        for (var round = 0; round < 1500; round++)
        {
            using var source = new ChunkedFileSource(path);
            var reads = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                var bytes = new byte[expected.Length];
                return source.Read(0, bytes) && bytes.AsSpan().SequenceEqual(expected);
            })).ToArray();
            Assert.All(await Task.WhenAll(reads), Assert.True);
        }
    }

    [Fact]
    public async Task Damaged_files_give_an_error_and_never_crash()
    {
        var random = new Random(20261223);
        foreach (var name in new[] { "A.pdf", "B.pdf", "S_signed.pdf", "E_enc.pdf" })
            for (var i = 0; i < 60; i++)
            {
                var bytes = File.ReadAllBytes(Fixture(name));
                for (var k = 0; k < 20; k++)
                {
                    var at = random.Next(bytes.Length);
                    bytes[at] = bytes[at] is >= (byte)'0' and <= (byte)'9' ? (byte)'9' : (byte)random.Next(256);
                }
                var path = Path.Combine(_dir, "damaged.pdf");
                File.WriteAllBytes(path, i % 5 == 0 ? bytes[..random.Next(1, bytes.Length)] : bytes);
                try
                {
                    var doc = await PdfDocument.OpenAsync(path);
                    try { await Render(doc, 0, new RenderArea(595, 842, 0, 0, 595, 842)); }
                    finally { await doc.CloseAsync(); }
                }
                catch (Exception e) when (e is PdfOpenException or InvalidOperationException)
                {
                    // A clear error is the right answer to a damaged file.
                }
            }
    }
}
