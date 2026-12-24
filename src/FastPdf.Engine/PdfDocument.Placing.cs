using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace FastPdf.Engine;

/// <summary>A run of text at a place in its box. X and Y are where its baseline starts, in points from the box's top left.</summary>
public sealed record PlacedRun(FontRun Font, double X, double Y);

/// <summary>
/// Text that the user put on a page, and optionally a plain area behind it that covers what was there. The file keeps
/// this description with the text, so that it can be changed again later. Top is the space above the first line.
/// </summary>
public sealed record PlacedText(int Page, string Id, PageRect Bounds, string Text, double Size, PdfColor Color, PdfColor? Cover, bool Bold, double Top = 0)
{
    internal string Encode()
    {
        static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        static string C(PdfColor c) => $"{c.R:X2}{c.G:X2}{c.B:X2}";
        var text = Convert.ToBase64String(Encoding.UTF8.GetBytes(Text));
        return string.Join('|', "1", N(Bounds.X), N(Bounds.Y), N(Bounds.Width), N(Bounds.Height), N(Size), C(Color), Cover is { } c ? C(c) : "-", Bold ? "1" : "0", N(Top), text);
    }

    /// <summary>Null when the description is damaged or comes from a later version.</summary>
    internal static PlacedText? Decode(int page, string id, string data)
    {
        var parts = data.Split('|');
        if (parts.Length != 11 || parts[0] != "1") return null;
        var numbers = new double[5];
        for (var i = 0; i < numbers.Length; i++)
            if (!double.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) || !(Math.Abs(numbers[i]) < 200_000)) return null;
        static PdfColor? C(string s) => uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? new PdfColor((byte)(v >> 16), (byte)(v >> 8), (byte)v) : null;
        if (C(parts[6]) is not { } color || numbers[4] is < 1 or > 1000 || !double.TryParse(parts[9], NumberStyles.Float, CultureInfo.InvariantCulture, out var top) || !(Math.Abs(top) < 200_000) || numbers[2] <= 0 || numbers[3] <= 0) return null;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(parts[10]));
            return new PlacedText(page, id, new PageRect(numbers[0], numbers[1], numbers[2], numbers[3]), text, numbers[4], color, C(parts[7]), parts[8] == "1", top);
        }
        catch (FormatException) { return null; }
    }
}

public sealed partial class PdfDocument
{
    private const string PlacedMark = "FastPdfText", MarkId = "Id", MarkData = "Data";

    public async Task<PlacedText> PlaceTextAsync(PlacedText item, IReadOnlyList<PlacedRun> runs)
    {
        if (!CanEditContent) throw new InvalidOperationException("這份 PDF 不允許修改內容。");
        item = item with { Id = Guid.NewGuid().ToString("N") };
        await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage(item.Page, page =>
        {
            void Do(nint p) => Draw(p, item, runs);
            void Undo(nint p)
            {
                TakeAway(p, item.Id);
                Generate(_version, p);
            }
            try { Do(page); }
            catch
            {
                // The page stays loaded, and the next change would write what is there already.
                TakeAway(page, item.Id);
                throw;
            }
            Record(new Edit(item.Page, Do, Undo));
            ForgetText(item.Page, false);
            return true;
        })).ConfigureAwait(false);
        return item;
    }

    /// <summary>
    /// Changes text that was added before, or takes it away when <paramref name="item"/> is null. PDFium then writes the
    /// stream with that text anew. Another program may have put the rest of the page into the same stream, so this works
    /// on a new version, which only stays when the rest of the page looks the same.
    /// </summary>
    public Task ChangePlacedAsync(PlacedText old, PlacedText? item, IReadOnlyList<PlacedRun> runs)
    {
        if (!CanEditContent) throw new InvalidOperationException("這份 PDF 不允許修改內容。");
        return RewriteAsync(old.Page, false, (input, output) => Task.Run(() => File.Move(input, output)), before =>
        {
            WithPage(old.Page, page =>
            {
                TakeAway(page, old.Id);
                if (item is not null) Draw(page, item with { Id = old.Id }, runs);
                else Generate(_version, page);
                return true;
            });
            Compare(before, old.Page, Grown(old), item is null ? null : Grown(item));
        }, CancellationToken.None);

        // Letters can reach a little outside their box.
        static PageRect Grown(PlacedText t) => new(t.Bounds.X - t.Size, t.Bounds.Y - t.Size / 2, t.Bounds.Width + 2 * t.Size, t.Bounds.Height + t.Size);
    }

    private static void CheckPages(FileVersion version)
    {
        if (!EveryPageExists(version.Doc)) throw new InvalidOperationException("這份 PDF 有些頁面已經損壞，所以不能加上文字或修改內容。");
    }

    private static void Generate(FileVersion version, nint page)
    {
        CheckPages(version);
        if (Native.FPDFPage_GenerateContent(page) == 0) throw new InvalidOperationException("無法修改這一頁。");
    }

    private void Draw(nint page, PlacedText item, IReadOnlyList<PlacedRun> runs)
    {
        CheckPages(_version);
        var display = DisplayMatrix(page, item.Page);
        var mark = (item.Id, item.Encode());
        if (item.Cover is { } cover)
        {
            var b = item.Bounds;
            (double X, double Y)[] corners = [display.Map(b.X, b.Y), display.Map(b.X + b.Width, b.Y), display.Map(b.X + b.Width, b.Y + b.Height), display.Map(b.X, b.Y + b.Height)];
            var path = Native.FPDFPageObj_CreateNewPath((float)corners[0].X, (float)corners[0].Y);
            foreach (var (x, y) in corners.Skip(1)) Native.FPDFPath_LineTo(path, (float)x, (float)y);
            Native.FPDFPath_Close(path);
            Native.FPDFPath_SetDrawMode(path, 1, 0);
            Native.FPDFPageObj_SetFillColor(path, cover.R, cover.G, cover.B, 255);
            Mark(path, mark);
            Native.FPDFPage_InsertObject(page, path);
        }
        foreach (var run in runs)
        {
            var (x, y) = display.Map(item.Bounds.X + run.X, item.Bounds.Y + run.Y);
            // Upright for the reader, also on a page that is stored turned.
            var matrix = new Affine(display.A, display.B, -display.C, -display.D, x, y);
            InsertText(page, run.Font, matrix, item.Size, (item.Color.R, item.Color.G, item.Color.B, 255), mark);
        }
        Generate(_version, page);
    }

    private void InsertText(nint page, FontRun run, Affine matrix, double size, (uint R, uint G, uint B, uint Alpha) color, (string Id, string Data)? mark)
    {
        var obj = NewText(_version, run, matrix, size, color);
        try { if (mark is { } m) Mark(obj, m); }
        catch
        {
            Native.FPDFPageObj_Destroy(obj);
            throw;
        }
        Native.FPDFPage_InsertObject(page, obj);
    }

    private static nint NewText(FileVersion version, FontRun run, Affine matrix, double size, (uint R, uint G, uint B, uint Alpha) color)
    {
        var obj = Native.FPDFPageObj_CreateTextObj(version.Doc, FontIn(version, run.Font), (float)size);
        if (obj == 0) throw new InvalidOperationException("無法加上文字。");
        if (Native.FPDFText_SetText(obj, run.Text) == 0)
        {
            Native.FPDFPageObj_Destroy(obj);
            throw new InvalidOperationException("無法加上文字。");
        }
        Native.FPDFPageObj_SetMatrix(obj, ToNative(matrix));
        Native.FPDFPageObj_SetFillColor(obj, color.R, color.G, color.B, color.Alpha);
        return obj;
    }

    private static FsMatrix ToNative(Affine m) => new() { A = (float)m.A, B = (float)m.B, C = (float)m.C, D = (float)m.D, E = (float)m.E, F = (float)m.F };

    private static unsafe nint FontIn(FileVersion version, FontData font)
    {
        if (version.Fonts.TryGetValue(font.Key, out var known)) return known;
        nint loaded;
        fixed (byte* p = font.Bytes) loaded = Native.FPDFText_LoadFont(version.Doc, p, (uint)font.Bytes.Length, Native.FontTrueType, 1);
        return loaded != 0 ? version.Fonts[font.Key] = loaded : throw new InvalidOperationException("無法使用這個字型。");
    }

    private void Mark(nint obj, (string Id, string Data) mark)
    {
        var added = Native.FPDFPageObj_AddMark(obj, PlacedMark);
        if (added == 0 || Native.FPDFPageObjMark_SetStringParam(_doc, obj, added, MarkId, mark.Id) == 0 ||
            Native.FPDFPageObjMark_SetStringParam(_doc, obj, added, MarkData, mark.Data) == 0) throw new InvalidOperationException("無法加上文字。");
    }

    private static unsafe nint MarkOf(nint obj, string name)
    {
        const int limit = 64;
        var buffer = stackalloc char[limit];
        var count = Native.FPDFPageObj_CountMarks(obj);
        for (var i = 0; i < count; i++)
        {
            var mark = Native.FPDFPageObj_GetMark(obj, new CULong((nuint)i));
            if (mark == 0 || Native.FPDFPageObjMark_GetName(mark, buffer, new CULong(limit * 2), out var bytes) == 0 || bytes.Value > limit * 2) continue;
            if (new string(buffer, 0, Math.Max(0, (int)bytes.Value / 2 - 1)) == name) return mark;
        }
        return 0;
    }

    private static unsafe string MarkValue(nint mark, string key)
    {
        if (Native.FPDFPageObjMark_GetParamStringValue(mark, key, null, new CULong(0), out var bytes) == 0 || bytes.Value is <= 2 or > 1 << 20) return "";
        var buffer = new char[(int)bytes.Value / 2];
        fixed (char* p = buffer) Native.FPDFPageObjMark_GetParamStringValue(mark, key, p, bytes, out _);
        return new string(buffer).TrimEnd('\0');
    }

    private static void TakeAway(nint page, string id)
    {
        foreach (var obj in ObjectsOf(page).ToArray())
            if (MarkOf(obj, PlacedMark) is var mark and not 0 && MarkValue(mark, MarkId) == id && Native.FPDFPage_RemoveObject(page, obj) != 0)
                Native.FPDFPageObj_Destroy(obj);
    }

    private static List<PlacedText> ReadPlaced(nint page, int pageIndex)
    {
        var items = new Dictionary<string, PlacedText>();
        foreach (var obj in ObjectsOf(page))
            if (MarkOf(obj, PlacedMark) is var mark and not 0 && MarkValue(mark, MarkId) is { Length: > 0 } id && !items.ContainsKey(id) &&
                PlacedText.Decode(pageIndex, id, MarkValue(mark, MarkData)) is { } item) items[id] = item;
        return [.. items.Values];
    }
}
