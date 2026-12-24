using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastPdf.Engine;
using SkiaSharp;

namespace FastPdf.App;

/// <summary>A stamp or signature that the user keeps. Text is null for one that is a picture. Width is in centimeters.</summary>
internal sealed record Stamp(string Id, string Name, double Width, StampText? Text)
{
    public const double Narrowest = 0.5, Widest = 20;
}

/// <summary>
/// Keeps stamps and signatures in the user's own profile. Windows encrypts the pictures for this user, because a
/// signature should not be of use to somebody who only gets hold of the file.
/// </summary>
internal sealed partial class StampStore(string folder)
{
    private const int Most = 100;

    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastPdf", "stamps");

    private string ListPath => Path.Combine(folder, "stamps.txt");
    private string PicturePath(string id) => Path.Combine(folder, $"{id}.stamp");

    public List<Stamp> Stamps { get; } = [];

    public static StampStore Load(string folder)
    {
        var store = new StampStore(folder);
        try
        {
            foreach (var line in File.ReadLines(store.ListPath).Take(Most))
                if (Read(line.Split('\t')) is { } stamp && store.Stamps.TrueForAll(s => s.Id != stamp.Id)) store.Stamps.Add(stamp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // None yet.
        }
        return store;
    }

    private static Stamp? Read(string[] line)
    {
        if (line.Length is not (3 or 8) || !Guid.TryParseExact(line[0], "N", out _) ||
            !double.TryParse(line[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var width) || !(width is >= Stamp.Narrowest and <= Stamp.Widest)) return null;
        if (line.Length == 3) return new Stamp(line[0], line[2], width, null);
        if (!Enum.TryParse<StampShape>(line[3], out var shape) || !Enum.IsDefined(shape) || !uint.TryParse(line[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c)) return null;
        return new Stamp(line[0], line[2], width, new StampText(shape, new PdfColor((byte)(c >> 16), (byte)(c >> 8), (byte)c), line[5], line[6], line[7]));
    }

    private void Save()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllLines(ListPath + ".new", Stamps.Select(s =>
        {
            var start = string.Create(CultureInfo.InvariantCulture, $"{s.Id}\t{s.Width:0.##}\t{SafeText.Line(s.Name)}");
            return s.Text is not { } t ? start : $"{start}\t{t.Shape}\t{t.Color.R:X2}{t.Color.G:X2}{t.Color.B:X2}\t{SafeText.Line(t.Top)}\t{SafeText.Line(t.Middle)}\t{SafeText.Line(t.Bottom)}";
        }));
        File.Move(ListPath + ".new", ListPath, overwrite: true);
    }

    public Stamp Add(string name, double width, StampText text) => Add(new Stamp(NewId(), name, width, text));

    public Stamp Add(string name, double width, WatermarkImage image)
    {
        ThrowIfFull();
        var id = NewId();
        var png = ToPng(image);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(PicturePath(id), OperatingSystem.IsWindows() ? Protection.Change(png, true) : png);
        return Add(new Stamp(id, name, width, null));
    }

    private Stamp Add(Stamp stamp)
    {
        ThrowIfFull();
        Stamps.Add(stamp);
        Save();
        return stamp;
    }

    private void ThrowIfFull()
    {
        if (Stamps.Count >= Most) throw new InvalidOperationException($"最多可以保存 {Most} 個印章，請先移除不用的。");
    }

    public Stamp Resize(Stamp stamp, double width)
    {
        var at = Stamps.FindIndex(s => s.Id == stamp.Id);
        if (at < 0 || Stamps[at].Width == width) return stamp;
        Stamps[at] = Stamps[at] with { Width = Math.Clamp(width, Stamp.Narrowest, Stamp.Widest) };
        Save();
        return Stamps[at];
    }

    public void Remove(Stamp stamp)
    {
        Stamps.RemoveAll(s => s.Id == stamp.Id);
        Save();
        if (stamp.Text is null) File.Delete(PicturePath(stamp.Id));
    }

    /// <summary>How the stamp looks today.</summary>
    public WatermarkImage Picture(Stamp stamp)
    {
        if (stamp.Text is { } text) return StampPictures.Draw(text, DateTime.Today);
        try
        {
            var file = File.ReadAllBytes(PicturePath(stamp.Id));
            return Watermarks.ReadImage(OperatingSystem.IsWindows() ? Protection.Change(file, false) : file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("這個印章的圖片打不開，請移除後重新加入。", e);
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static byte[] ToPng(WatermarkImage image)
    {
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var picture = SKImage.FromPixelCopy(info, image.Pixels);
        using var data = picture.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The encryption that Windows does with a key of the signed-in user.</summary>
    [SupportedOSPlatform("windows")]
    private static unsafe partial class Protection
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Blob { public uint Length; public byte* Data; }

        public static byte[] Change(byte[] data, bool protect)
        {
            const uint noWindow = 1;
            fixed (byte* p = data)
            {
                var input = new Blob { Length = (uint)data.Length, Data = p };
                Blob output;
                var ok = protect ? CryptProtectData(&input, 0, null, 0, 0, noWindow, &output) : CryptUnprotectData(&input, 0, null, 0, 0, noWindow, &output);
                if (ok == 0) throw new IOException("Windows could not encrypt or decrypt the picture.");
                try { return new ReadOnlySpan<byte>(output.Data, (int)output.Length).ToArray(); }
                finally { LocalFree(output.Data); }
            }
        }

        [LibraryImport("crypt32")] private static partial int CryptProtectData(Blob* input, nint description, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* output);
        [LibraryImport("crypt32")] private static partial int CryptUnprotectData(Blob* input, nint description, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* output);
        [LibraryImport("kernel32")] private static partial nint LocalFree(void* memory);
    }
}
