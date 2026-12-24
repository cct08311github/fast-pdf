using System.Buffers.Binary;
using System.IO.Compression;

namespace FastPdf.Engine.Word;

/// <summary>Writes PNG pictures.</summary>
internal static class Png
{
    private static readonly uint[] Table = [.. Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ c >> 1 : c >> 1;
        return c;
    })];

    /// <param name="image">Rows of blue, green, red and alpha. Alpha is left out, because pages are opaque.</param>
    public static byte[] Write(WatermarkImage image)
    {
        using var result = new MemoryStream();
        result.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), image.Height);
        (head[8], head[9]) = (8, 2);
        Chunk("IHDR"u8, head);
        using var data = new MemoryStream();
        using (var packed = new ZLibStream(data, CompressionLevel.Optimal, leaveOpen: true))
        {
            var row = new byte[image.Width * 3 + 1];
            for (var y = 0; y < image.Height; y++)
            {
                // Each value is stored as the difference to the pixel on the left, which packs better.
                row[0] = 1;
                (int b, int g, int r) = (0, 0, 0);
                for (int x = 0, at = y * image.Width * 4; x < image.Width; x++, at += 4)
                {
                    var (nb, ng, nr) = (image.Pixels[at], image.Pixels[at + 1], image.Pixels[at + 2]);
                    (row[x * 3 + 1], row[x * 3 + 2], row[x * 3 + 3]) = ((byte)(nr - r), (byte)(ng - g), (byte)(nb - b));
                    (b, g, r) = (nb, ng, nr);
                }
                packed.Write(row);
            }
        }
        Chunk("IDAT"u8, data.ToArray());
        Chunk("IEND"u8, []);
        return result.ToArray();

        void Chunk(ReadOnlySpan<byte> kind, ReadOnlySpan<byte> bytes)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, bytes.Length);
            result.Write(number);
            result.Write(kind);
            result.Write(bytes);
            var crc = uint.MaxValue;
            foreach (var value in kind) crc = Table[(crc ^ value) & 255] ^ crc >> 8;
            foreach (var value in bytes) crc = Table[(crc ^ value) & 255] ^ crc >> 8;
            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            result.Write(number);
        }
    }
}
