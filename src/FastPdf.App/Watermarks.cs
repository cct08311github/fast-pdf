using System.Security.Cryptography;
using FastPdf.Engine;
using SkiaSharp;

namespace FastPdf.App;

internal enum MarkPlace { Center, Tiled, TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>What a watermark looks like. Size is its width as a part of the page's width, and Angle is in degrees against the clock.</summary>
internal sealed record WatermarkSettings(bool UseImage, string Text, string ImagePath, double Size, double Opacity, double Angle, PdfColor Color, MarkPlace Place, bool Under)
{
    public static WatermarkSettings Default { get; } = new(false, "機密", "", 0.55, 0.2, 45, new PdfColor(128, 128, 128), MarkPlace.Center, false);

    /// <summary>SHA-256 of the file shown in the preview. Older settings only have the path.</summary>
    public string? ImageHash { get; init; }

    /// <summary>What is missing before it can be used, or null.</summary>
    public string? Problem => UseImage ? (ImagePath.Length == 0 ? "請先選擇圖片。" : null) : string.IsNullOrWhiteSpace(Text) ? "請輸入浮水印文字。" : null;
}

/// <summary>Works out where the marks of a watermark go.</summary>
internal static class Watermarks
{
    private const int MaxImageSide = 1600, MaxMarks = 200;
    private const long MaxImageFile = 100 << 20, MaxImagePixels = 100_000_000;

    /// <summary>Reads the picture or finds the fonts once, and returns what places the marks on a page of any size.</summary>
    public static Func<PageSize, IReadOnlyList<WatermarkMark>> Prepare(WatermarkSettings settings, WatermarkImage? image = null)
    {
        if (settings.Problem is { } problem) throw new InvalidOperationException(problem);
        if (settings.UseImage) image ??= ReadConfirmed(settings);
        else image = null;
        var runs = settings.UseImage ? [] : Fonts.Choose(settings.Text.Trim(), "", true, false);
        return page => Place(settings, runs, image, page);
    }

    private static IReadOnlyList<WatermarkMark> Place(WatermarkSettings settings, IReadOnlyList<FontRun> runs, WatermarkImage? image, PageSize page)
    {
        const double margin = 28, inkHeight = 0.72;
        var width = settings.Size * page.Width;
        // Size is the font size for text, and the width for a picture.
        double size, height;
        if (image is not null)
        {
            size = width = Math.Min(width, page.Height * 0.95 * image.Width / image.Height);
            height = width * image.Height / image.Width;
        }
        else
        {
            var ems = Math.Max(0.1, runs.Sum(r => r.Width));
            size = Math.Clamp(width / ems, 4, Math.Max(4, page.Height * 0.5));
            width = size * ems;
            height = size * inkHeight;
        }
        var (sin, cos) = Math.SinCos(settings.Angle * Math.PI / 180);
        double boxWidth = Math.Abs(cos) * width + Math.Abs(sin) * height, boxHeight = Math.Abs(sin) * width + Math.Abs(cos) * height;

        WatermarkMark At(double x, double y) => new(runs, image, x - (cos * width / 2 - sin * height / 2), y + (sin * width / 2 + cos * height / 2),
            settings.Angle, size, settings.Color, settings.Opacity);

        double left = margin + boxWidth / 2, top = margin + boxHeight / 2, right = page.Width - left, bottom = page.Height - top;
        return settings.Place switch
        {
            MarkPlace.Tiled => Tiles(),
            MarkPlace.TopLeft => [At(left, top)],
            MarkPlace.TopRight => [At(right, top)],
            MarkPlace.BottomLeft => [At(left, bottom)],
            MarkPlace.BottomRight => [At(right, bottom)],
            _ => [At(page.Width / 2, page.Height / 2)],
        };

        List<WatermarkMark> Tiles()
        {
            double across = boxWidth + 40, down = boxHeight + 50;
            var spread = Math.Sqrt(Math.Max(1, page.Width / across * (page.Height / down) / MaxMarks));
            (across, down) = (across * spread, down * spread);
            var marks = new List<WatermarkMark>();
            // From the middle outwards, every other row moved by half, and only marks that are at least partly on the page.
            var rows = (int)Math.Ceiling((page.Height / 2 + boxHeight / 2) / down);
            var columns = (int)Math.Ceiling((page.Width / 2 + boxWidth / 2) / across) + 1;
            for (var row = -rows; row <= rows; row++)
                for (var column = -columns; column <= columns; column++)
                {
                    var (x, y) = (page.Width / 2 + (column + (row & 1) * 0.5) * across, page.Height / 2 + row * down);
                    if (x + boxWidth / 2 > 0 && x - boxWidth / 2 < page.Width && y + boxHeight / 2 > 0 && y - boxHeight / 2 < page.Height) marks.Add(At(x, y));
                }
            return marks;
        }
    }

    public static WatermarkImage ReadConfirmed(WatermarkSettings settings)
    {
        if (settings.ImageHash is null) throw new InvalidOperationException("請先在浮水印設定中重新預覽並確認圖片。");
        return ReadWatermark(settings.ImagePath, settings.ImageHash).Image;
    }

    /// <summary>Compare and decode the same bytes. The file may change even while the preview is open.</summary>
    public static (WatermarkImage Image, string Hash) ReadWatermark(string path, string? expectedHash = null)
    {
        var bytes = ReadFile(path);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (expectedHash is not null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("浮水印圖片已變更，請在浮水印設定中重新預覽並確認。");
        return (ReadImage(bytes), hash);
    }

    public static WatermarkImage ReadImage(string path) => ReadImage(ReadFile(path));

    private static byte[] ReadFile(string path)
    {
        // One look at the file, because someone else could change it between two.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > MaxImageFile) throw new InvalidOperationException("圖片檔案太大，請改用較小的圖片。");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Reads a picture file and makes it smaller when it has far more detail than a page needs.</summary>
    public static WatermarkImage ReadImage(byte[] file)
    {
        const string problem = "這個檔案不是可用的圖片，請改用 PNG 或 JPG。";
        using var data = SKData.CreateCopy(file);
        using var codec = SKCodec.Create(data) ?? throw new InvalidOperationException(problem);
        // A photo can be read at half its size and less. Other kinds only come as they are.
        var size = codec.GetScaledDimensions(Math.Min(1f, 2f * MaxImageSide / Math.Max(codec.Info.Width, codec.Info.Height)));
        if ((long)size.Width * size.Height > MaxImagePixels) throw new InvalidOperationException("圖片尺寸太大，請改用較小的圖片。");
        using var full = SKBitmap.Decode(codec, new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul)) ?? throw new InvalidOperationException(problem);
        // A camera notes how it was held; the picture itself is stored lying down.
        var turned = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (width, height) = turned ? (full.Height, full.Width) : (full.Width, full.Height);
        var scale = Math.Min(1f, (float)MaxImageSide / Math.Max(width, height));
        using var result = new SKBitmap(new SKImageInfo(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(result))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale((float)result.Width / width, (float)result.Height / height);
            canvas.Concat(codec.EncodedOrigin switch
            {
                SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
                SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
                SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
                SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightTop => new SKMatrix(0, -1, width, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, width, -1, 0, height, 0, 0, 1),
                SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, height, 0, 0, 1),
                _ => SKMatrix.Identity,
            });
            using var picture = SKImage.FromBitmap(full);
            canvas.DrawImage(picture, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        return ToImage(result);
    }

    public static WatermarkImage ToImage(SKBitmap bitmap)
    {
        using var pixmap = bitmap.PeekPixels();
        var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var pixels = new byte[info.BytesSize];
        unsafe
        {
            fixed (byte* p = pixels)
                if (!pixmap.ReadPixels(info, (nint)p, info.RowBytes)) throw new InvalidOperationException("無法使用這張圖片。");
        }
        return new WatermarkImage(pixels, bitmap.Width, bitmap.Height);
    }
}
