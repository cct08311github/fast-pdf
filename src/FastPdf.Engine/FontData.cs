using System.Buffers.Binary;

namespace FastPdf.Engine;

/// <summary>The data of a font file with one TrueType font. The key says which font it is.</summary>
public sealed class FontData
{
    private const uint Collection = 0x74746366, Outlines = 0x676C7966, Variations = 0x66766172;
    private const int HeaderSize = 12, RecordSize = 16;

    public string Key { get; }
    public byte[] Bytes { get; }

    private FontData(string key, byte[] bytes) => (Key, Bytes) = (key, bytes);

    /// <summary>
    /// Takes one font out of a file, which can hold several. Null when the font has no TrueType outlines or is a variable
    /// font, because PDFium cannot put those into a PDF.
    /// </summary>
    public static FontData? FromFile(string key, byte[] file, int index)
    {
        try
        {
            uint At(long place) => BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(checked((int)place)));
            var many = At(0) == Collection;
            if (!many && index != 0 || many && (uint)index >= At(8)) return null;
            var start = many ? At(12 + 4L * index) : 0;
            var count = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(checked((int)start + 4)));
            var tables = Enumerable.Range(0, count).Select(i => start + HeaderSize + (long)RecordSize * i)
                .Select(p => (Record: (int)p, Tag: At(p), From: At(p + 8), Length: At(p + 12))).ToArray();
            if (!tables.Any(t => t.Tag == Outlines) || tables.Any(t => t.Tag == Variations)) return null;
            if (!many) return new FontData(key, file);

            var size = HeaderSize + RecordSize * count + tables.Sum(t => (long)(t.Length + 3 & ~3u));
            if (size > file.Length + 4L * count) return null;
            var result = new byte[size];
            file.AsSpan((int)start, HeaderSize + RecordSize * count).CopyTo(result);
            var to = HeaderSize + RecordSize * count;
            for (var i = 0; i < count; i++)
            {
                file.AsSpan(checked((int)tables[i].From), checked((int)tables[i].Length)).CopyTo(result.AsSpan(to));
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(HeaderSize + RecordSize * i + 8), (uint)to);
                to += (int)(tables[i].Length + 3 & ~3u);
            }
            return new FontData(key, result);
        }
        catch (Exception e) when (e is ArgumentException or OverflowException) { return null; }
    }
}
