using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace FastPdf.Engine;

/// <summary>
/// Writes a PDF whose pages are pictures and nothing else. It is written here, byte by byte, so that nothing of the
/// original document can get into it.
/// </summary>
internal sealed class PictureFile : IDisposable
{
    private const int Catalog = 1, Pages = 2;

    private readonly FileStream _file;
    private readonly SortedDictionary<int, long> _places = [];
    private readonly List<int> _pages = [];
    private int _last = Pages;

    public PictureFile(string path)
    {
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        Write("%PDF-1.7\n%\u00e2\u00e3\u00cf\u00d3\n");
    }

    public int Count => _pages.Count;

    /// <param name="pixels">Rows of blue, green, red and one byte that is not used.</param>
    /// <param name="jpeg">Makes a JPEG of the pixels. Used when that is much smaller.</param>
    public void Add(PageSize page, byte[] pixels, int width, int height, Func<byte[], int, int, byte[]?>? jpeg)
    {
        var gray = IsGray(pixels, width * height);
        var (data, filter) = (Pack(pixels, width, height, gray), $"/FlateDecode /DecodeParms << /Predictor 15 /Colors {(gray ? 1 : 3)} /BitsPerComponent 8 /Columns {width} >>");
        // Text stays sharp without loss. Photos and scans would become very large that way.
        const int large = 1_200_000;
        if (data.Length > large && jpeg?.Invoke(pixels, width, height) is { } made && PhotoData.CleanJpeg(made) is { } small && small.Length < data.Length / 2) (data, filter, gray) = (small, "/DCTDecode", false);

        var image = Begin();
        Write($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /{(gray ? "DeviceGray" : "DeviceRGB")} /BitsPerComponent 8 /Filter {filter} /Length {data.Length} >>\nstream\n");
        _file.Write(data);
        Write("\nendstream\nendobj\n");
        var (w, h) = (Number(page.Width), Number(page.Height));
        var show = $"q {w} 0 0 {h} 0 0 cm /P Do Q";
        var contents = Begin();
        Write($"<< /Length {show.Length} >>\nstream\n{show}\nendstream\nendobj\n");
        _pages.Add(Begin());
        Write($"<< /Type /Page /Parent {Pages} 0 R /MediaBox [0 0 {w} {h}] /Resources << /XObject << /P {image} 0 R >> >> /Contents {contents} 0 R >>\nendobj\n");
    }

    public void Finish()
    {
        _places[Catalog] = _file.Position;
        Write($"{Catalog} 0 obj\n<< /Type /Catalog /Pages {Pages} 0 R >>\nendobj\n");
        _places[Pages] = _file.Position;
        Write($"{Pages} 0 obj\n<< /Type /Pages /Count {_pages.Count} /Kids [{string.Join(' ', _pages.Select(p => $"{p} 0 R"))}] >>\nendobj\n");
        var table = _file.Position;
        Write($"xref\n0 {_last + 1}\n0000000000 65535 f \n");
        foreach (var place in _places.Values) Write($"{place:D10} 00000 n \n");
        Write($"trailer\n<< /Size {_last + 1} /Root {Catalog} 0 R >>\nstartxref\n{table}\n%%EOF\n");
        _file.Flush();
    }

    public void Dispose() => _file.Dispose();

    private int Begin()
    {
        _places[++_last] = _file.Position;
        Write($"{_last} 0 obj\n");
        return _last;
    }

    private void Write(string text) => _file.Write(Encoding.Latin1.GetBytes(text));

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool IsGray(byte[] pixels, int count)
    {
        for (var i = 0; i < count * 4; i += 4)
            if (pixels[i] != pixels[i + 1] || pixels[i] != pixels[i + 2]) return false;
        return true;
    }

    /// <summary>Every row holds the differences to the row above, which compresses better.</summary>
    private static byte[] Pack(byte[] pixels, int width, int height, bool gray)
    {
        const byte up = 2;
        var colors = gray ? 1 : 3;
        var output = new MemoryStream();
        using (var packed = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            var (above, row, line) = (new byte[width * colors], new byte[width * colors], new byte[width * colors + 1]);
            line[0] = up;
            for (var y = 0; y < height; y++)
            {
                var from = y * width * 4;
                if (gray)
                    for (var x = 0; x < width; x++) row[x] = pixels[from + x * 4];
                else
                    for (var x = 0; x < width; x++)
                    {
                        row[x * 3] = pixels[from + x * 4 + 2];
                        row[x * 3 + 1] = pixels[from + x * 4 + 1];
                        row[x * 3 + 2] = pixels[from + x * 4];
                    }
                for (var i = 0; i < row.Length; i++) line[i + 1] = (byte)(row[i] - above[i]);
                packed.Write(line);
                (above, row) = (row, above);
            }
        }
        return output.ToArray();
    }
}
