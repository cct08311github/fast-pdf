using System.Globalization;
using FastPdf.Engine;
using SkiaSharp;

namespace FastPdf.App;

internal enum StampShape { Box, Round }

/// <summary>A stamp made of words. In the lines, {date} stands for the day it is used and {roc} for that day in the years of the Republic.</summary>
internal sealed record StampText(StampShape Shape, PdfColor Color, string Top, string Middle, string Bottom)
{
    public string[] Lines(DateTime day) => [.. new[] { Top, Middle, Bottom }.Select(l => l
        .Replace("{date}", day.ToString("yyyy.MM.dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{roc}", $"{day.Year - 1911}.{day:MM.dd}", StringComparison.Ordinal).Trim())];
}

/// <summary>Draws stamps made of words, and turns photos and scans of stamps and signatures into pictures without paper.</summary>
internal static class StampPictures
{
    private const int Side = 1000;

    public static WatermarkImage Draw(StampText stamp, DateTime day)
    {
        var lines = stamp.Lines(day);
        if (lines.All(l => l.Length == 0)) throw new InvalidOperationException("請輸入印章上的文字。");
        return stamp.Shape == StampShape.Round ? DrawRound(lines, stamp.Color) : DrawBox([.. lines.Where(l => l.Length > 0)], stamp.Color);
    }

    private static WatermarkImage DrawBox(string[] lines, PdfColor color)
    {
        const float line = 26, inside = 70, gap = 1.3f;
        // One line is as wide as the stamp; the others have the same size.
        var size = Math.Min(360f, (Side - 2 * (line + inside)) / (float)lines.Max(l => Width(l)));
        var height = (int)Math.Ceiling(2 * (line + inside * 0.7f) + size * (1 + (lines.Length - 1) * gap));
        var width = (int)Math.Ceiling(lines.Max(l => Width(l)) * size + 2 * (line + inside));
        return Paint(width, height, canvas =>
        {
            using var frame = Pen(color, line);
            canvas.DrawRoundRect(line / 2 + 2, line / 2 + 2, width - line - 4, height - line - 4, 30, 30, frame);
            for (var i = 0; i < lines.Length; i++) Write(canvas, lines[i], size, width / 2f, line + inside * 0.7f + size * (0.5f + i * gap), color);
        });
    }

    /// <summary>The round stamp of offices: the unit above, the date in the middle and the name below.</summary>
    private static WatermarkImage DrawRound(string[] lines, PdfColor color) => Paint(Side, Side, canvas =>
    {
        const float line = 24, half = Side / 2f, radius = half - line, band = 125;
        using var frame = Pen(color, line);
        canvas.DrawCircle(half, half, radius, frame);
        var split = lines[1].Length > 0;
        if (split)
        {
            using var thin = Pen(color, line * 0.7f);
            var reach = MathF.Sqrt(radius * radius - band * band);
            canvas.DrawLine(half - reach, half - band, half + reach, half - band, thin);
            canvas.DrawLine(half - reach, half + band, half + reach, half + band, thin);
            Fit(lines[1], half, 190, 2 * reach - 60);
        }
        // Above and below there is less room the closer to the edge.
        var middle = split ? band + (radius - band) * 0.42f : radius * 0.35f;
        Fit(lines[0], half - middle, 200, 2 * MathF.Sqrt(radius * radius - (middle + 90) * (middle + 90)) - 20);
        Fit(lines[2], half + middle, 200, 2 * MathF.Sqrt(radius * radius - (middle + 90) * (middle + 90)) - 20);

        void Fit(string text, float y, float most, float room)
        {
            if (text.Length > 0) Write(canvas, text, Math.Min(most, room / (float)Width(text)), half, y, color);
        }
    });

    private static double Width(string text) => Math.Max(0.1, Fonts.WidthOf(text, true));

    private static SKPaint Pen(PdfColor color, float width) => new() { Color = new SKColor(color.R, color.G, color.B), IsStroke = true, StrokeWidth = width, IsAntialias = true };

    /// <summary>Writes a line around a middle.</summary>
    private static void Write(SKCanvas canvas, string text, float size, float x, float y, PdfColor color)
    {
        using var paint = new SKPaint { Color = new SKColor(color.R, color.G, color.B), IsAntialias = true };
        var runs = Fonts.Choose(text, "", true, false);
        x -= (float)runs.Sum(r => r.Width) * size / 2;
        foreach (var run in runs)
        {
            using var typeface = SKFontManager.Default.MatchFamily(Fonts.FamilyOf(run), SKFontStyle.Bold);
            using var font = new SKFont(typeface, size) { Subpixel = true, LinearMetrics = true, Hinting = SKFontHinting.None };
            canvas.DrawText(run.Text, x, y + size * 0.37f, font, paint);
            x += (float)run.Width * size;
        }
    }

    private static WatermarkImage Paint(int width, int height, Action<SKCanvas> draw)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            draw(canvas);
        }
        return Watermarks.ToImage(bitmap);
    }

    // Photos and scans

    /// <summary>
    /// Makes the paper transparent and cuts away what is empty around the ink. The paper may be grey or lie in a shadow,
    /// so its color is looked up in every part of the picture.
    /// </summary>
    public static WatermarkImage WithoutPaper(WatermarkImage image)
    {
        const int cell = 48;
        // Less than this is dirt on the paper, and more than that is full ink.
        const double nothing = 0.13, full = 0.5;
        var (width, height, pixels) = (image.Width, image.Height, image.Pixels.ToArray());
        // On white, in case the picture already has clear parts.
        for (var i = 0; i < pixels.Length; i += 4)
            for (var c = 0; c < 3; c++) pixels[i + c] = (byte)(255 - (255 - pixels[i + c]) * pixels[i + 3] / 255);
        var (columns, rows) = ((width + cell - 1) / cell, (height + cell - 1) / cell);
        var overall = Paper(pixels, width, 0, 0, width, height, Math.Max(1, Math.Max(width, height) / 300));
        var papers = new (double B, double G, double R)[columns * rows];
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < columns; x++)
            {
                // Somewhat larger than the cell. When ink fills all of it, there is no paper to see, and the whole picture decides.
                var paper = Paper(pixels, width, Math.Max(0, (x - 1) * cell), Math.Max(0, (y - 1) * cell), Math.Min(width, (x + 2) * cell), Math.Min(height, (y + 2) * cell), 3);
                papers[y * columns + x] = Close(paper, overall) ? paper : overall;
            }
        var result = new byte[pixels.Length];
        int left = width, top = height, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = (y * width + x) * 4;
                var paper = Between(papers, columns, rows, (x + 0.5) / cell - 0.5, (y + 0.5) / cell - 0.5);
                var ink = Math.Max(1 - pixels[at] / paper.B, Math.Max(1 - pixels[at + 1] / paper.G, 1 - pixels[at + 2] / paper.R));
                var alpha = Math.Clamp((ink - nothing) / (full - nothing), 0, 1);
                if (alpha <= 0) continue;
                // The color of the ink alone, without the paper that shines through.
                var share = Math.Clamp(Math.Max(ink, alpha), 0.05, 1);
                result[at] = Ink(pixels[at], paper.B, share);
                result[at + 1] = Ink(pixels[at + 1], paper.G, share);
                result[at + 2] = Ink(pixels[at + 2], paper.R, share);
                result[at + 3] = (byte)Math.Round(alpha * 255);
                if (alpha < 0.3) continue;
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
            }
        return Cut(new WatermarkImage(result, width, height), left, top, right, bottom);

        static byte Ink(byte value, double paper, double share) => (byte)Math.Clamp(Math.Round((value - (1 - share) * paper) / share), 0, 255);
        static bool Close((double B, double G, double R) a, (double B, double G, double R) b) =>
            Math.Abs(a.B - b.B) < 0.3 * b.B && Math.Abs(a.G - b.G) < 0.3 * b.G && Math.Abs(a.R - b.R) < 0.3 * b.R;
    }

    /// <summary>Cuts away what is clear around a picture.</summary>
    public static WatermarkImage Trim(WatermarkImage image)
    {
        int left = image.Width, top = image.Height, right = -1, bottom = -1;
        for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
                if (image.Pixels[(y * image.Width + x) * 4 + 3] > 20) (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
        return Cut(image, left, top, right, bottom);
    }

    private static WatermarkImage Cut(WatermarkImage image, int left, int top, int right, int bottom)
    {
        if (right - left < 4 || bottom - top < 4) throw new InvalidOperationException("這張圖片裡看不出印章或簽名，請換一張比較清楚的。");
        const int edge = 3;
        (left, top) = (Math.Max(0, left - edge), Math.Max(0, top - edge));
        return Part(image, left, top, Math.Min(image.Width, right + edge + 1) - left, Math.Min(image.Height, bottom + edge + 1) - top);
    }

    public static WatermarkImage Part(WatermarkImage image, int left, int top, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++) image.Pixels.AsSpan(((top + y) * image.Width + left) * 4, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
        return new WatermarkImage(pixels, width, height);
    }

    /// <summary>The color of the paper in a part of the picture: brighter than most of it, but not the brightest speck.</summary>
    private static (double B, double G, double R) Paper(byte[] pixels, int width, int left, int top, int right, int bottom, int step)
    {
        Span<int> seen = stackalloc int[256];
        seen.Clear();
        var count = 0;
        for (var y = top; y < bottom; y += step)
            for (var x = left; x < right; x += step)
            {
                seen[Light(pixels, (y * width + x) * 4)]++;
                count++;
            }
        var from = 255;
        for (var sum = 0; from > 0; from--)
            if ((sum += seen[from]) > count / 4) break;
        double b = 0, g = 0, r = 0, n = 0;
        for (var y = top; y < bottom; y += step)
            for (var x = left; x < right; x += step)
            {
                var at = (y * width + x) * 4;
                if (Light(pixels, at) < from) continue;
                (b, g, r, n) = (b + pixels[at], g + pixels[at + 1], r + pixels[at + 2], n + 1);
            }
        return (Math.Max(1, b / n), Math.Max(1, g / n), Math.Max(1, r / n));

        // The weakest color counts, because red ink is as bright as paper in red.
        static int Light(byte[] p, int at) => Math.Min(p[at], Math.Min(p[at + 1], p[at + 2]));
    }

    private static (double B, double G, double R) Between((double B, double G, double R)[] papers, int columns, int rows, double x, double y)
    {
        var (left, top) = (Math.Clamp((int)Math.Floor(x), 0, columns - 1), Math.Clamp((int)Math.Floor(y), 0, rows - 1));
        var (right, bottom) = (Math.Min(left + 1, columns - 1), Math.Min(top + 1, rows - 1));
        var (fx, fy) = (Math.Clamp(x - left, 0, 1), Math.Clamp(y - top, 0, 1));
        var (a, b, c, d) = (papers[top * columns + left], papers[top * columns + right], papers[bottom * columns + left], papers[bottom * columns + right]);
        double Mix(double p, double q, double r, double s) => (p * (1 - fx) + q * fx) * (1 - fy) + (r * (1 - fx) + s * fx) * fy;
        return (Mix(a.B, b.B, c.B, d.B), Mix(a.G, b.G, c.G, d.G), Mix(a.R, b.R, c.R, d.R));
    }
}
