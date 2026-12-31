using System.Buffers.Binary;

namespace FastPdf.Engine;

/// <summary>
/// Takes out of a photo what a camera or a program wrote about it: place, time, device, author, and small copies of the
/// picture before it was changed. The picture itself stays the same, byte for byte.
/// </summary>
internal static class PhotoData
{
    private const int Header = 18;
    private const int MostBytes = 500 << 20;

    /// <summary>Takes other filters off a photo. Returns null when one of them is not known here.</summary>
    public static byte[]? Unwrap(byte[] data, ReadOnlySpan<string?> filters, bool withoutSettings)
    {
        if (filters.Length > 0 && !withoutSettings) return null;
        foreach (var filter in filters)
        {
            var next = filter switch
            {
                "/ASCII85Decode" => Ascii85(data, MostBytes),
                "/ASCIIHexDecode" => Hex(data),
                "/FlateDecode" => Inflate(data),
                _ => null,
            };
            if (next is null) return null;
            data = next;
        }
        return data;
    }

    internal static byte[]? Ascii85(byte[] data, int limit)
    {
        using var output = new MemoryStream(Math.Min(data.Length, limit));
        Span<byte> group = stackalloc byte[4];
        var (value, count) = (0UL, 0);
        foreach (var b in data)
        {
            if (b == '~') break;
            if (b is 0 or 9 or 10 or 12 or 13 or 32) continue;
            if (b == 'z' && count == 0)
            {
                if (output.Length + 4 > limit) return null;
                output.Write([0, 0, 0, 0]);
                continue;
            }
            if (b is < (byte)'!' or > (byte)'u') return null;
            value = value * 85 + b - '!';
            if (++count < 5) continue;
            if (value > uint.MaxValue || output.Length + 4 > limit) return null;
            BinaryPrimitives.WriteUInt32BigEndian(group, (uint)value);
            output.Write(group);
            (value, count) = (0, 0);
        }
        if (count == 1) return null;
        if (count > 0)
        {
            for (var i = count; i < 5; i++) value = value * 85 + 84;
            if (value > uint.MaxValue || output.Length + count - 1 > limit) return null;
            BinaryPrimitives.WriteUInt32BigEndian(group, (uint)value);
            output.Write(group[..(count - 1)]);
        }
        return output.ToArray();
    }

    private static byte[]? Hex(byte[] data)
    {
        using var output = new MemoryStream(Math.Min(data.Length / 2, MostBytes));
        var high = -1;
        foreach (var b in data)
        {
            if (b == '>') break;
            if (b is 0 or 9 or 10 or 12 or 13 or 32) continue;
            if (!char.IsAsciiHexDigit((char)b) || output.Length == MostBytes) return null;
            var digit = b <= '9' ? b - '0' : (b | 32) - 'a' + 10;
            if (high < 0) high = digit;
            else
            {
                output.WriteByte((byte)(high << 4 | digit));
                high = -1;
            }
        }
        if (high >= 0) output.WriteByte((byte)(high << 4));
        return output.ToArray();
    }

    private static byte[]? Inflate(byte[] data)
    {
        using var output = new MemoryStream();
        try
        {
            using var zip = new System.IO.Compression.ZLibStream(new MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
            var buffer = new byte[1 << 16];
            for (int count; (count = zip.Read(buffer)) > 0;)
            {
                output.Write(buffer, 0, count);
                if (output.Length > MostBytes) return null;
            }
        }
        // Damaged data can also end in an exception of the library behind it.
        catch (Exception e) when (e is InvalidDataException or IOException) { return null; }
        return output.ToArray();
    }

    /// <summary>Returns null when the file is not built the way it should be.</summary>
    public static byte[]? CleanJpeg(byte[] data)
    {
        const byte startOfScan = 0xDA, end = 0xD9;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        using var output = new MemoryStream(data.Length);
        output.Write(data, 0, 2);
        for (var at = 2; at + 1 < data.Length;)
        {
            if (data[at] != 0xFF) return null;
            // More of these can stand before a marker.
            if (data[at + 1] == 0xFF) { at++; continue; }
            var marker = data[at + 1];
            if (marker == end)
            {
                // Some cameras add more pictures after the end.
                output.Write(data, at, 2);
                return output.ToArray();
            }
            if (at + 4 > data.Length) return null;
            var length = 2 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 2));
            if (length < 4 || at + length > data.Length) return null;
            var part = data.AsSpan(at, length);
            if (marker == 0xE0 && part.Length > Header && part[4..].StartsWith("JFIF\0"u8))
            {
                // A small copy of the picture can follow. Its size is in the last two bytes.
                output.Write([0xFF, marker, 0, Header - 2]);
                output.Write(part[4..(Header - 2)]);
                output.Write([0, 0]);
            }
            else if (!IsAboutThePhoto(marker, part[4..])) output.Write(part);
            at += length;
            if (marker != startOfScan) continue;
            var from = at;
            while (at + 1 < data.Length && (data[at] != 0xFF || data[at + 1] is 0 or 0xFF or (>= 0xD0 and <= 0xD7))) at++;
            // Without an end the rest belongs to the picture, because nothing else began in it.
            if (at + 1 >= data.Length) at = data.Length;
            output.Write(data, from, at - from);
            if (at == data.Length) return output.ToArray();
        }
        return null;
    }

    /// <summary>Sizes, color profile and color model decide how the picture looks. Everything else for programs is about it.</summary>
    private static bool IsAboutThePhoto(byte marker, ReadOnlySpan<byte> contents) => marker switch
    {
        0xE0 => !contents.StartsWith("JFIF\0"u8),
        0xE2 => !contents.StartsWith("ICC_PROFILE\0"u8),
        0xEE => !contents.StartsWith("Adobe"u8),
        0xFE or >= 0xE1 and <= 0xEF => true,
        _ => false,
    };

    public static byte[]? CleanJpeg2000(byte[] data)
    {
        // Only the picture, without a file around it.
        if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0x4F, 0xFF, 0x51])) return WithoutComments(data);
        Span<byte> box = stackalloc byte[8];
        var hasPicture = false;
        using var output = new MemoryStream(data.Length);
        for (long at = 0; at < data.Length;)
        {
            if (at + 8 > data.Length) return null;
            var head = data.AsSpan((int)at);
            long length = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (length == 1 && head.Length >= 16) length = (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(head[8..]), long.MaxValue / 2);
            else if (length == 0) length = data.Length - at;
            if (length < 8 || at + length > data.Length) return null;
            var from = BinaryPrimitives.ReadUInt32BigEndian(head) == 1 ? 16 : 8;
            if (length < from) return null;
            if (head.Slice(4, 4) is var kind && (kind.SequenceEqual("jP  "u8) || kind.SequenceEqual("ftyp"u8) || kind.SequenceEqual("jp2h"u8) || kind.SequenceEqual("jpch"u8) || kind.SequenceEqual("jplh"u8) || kind.SequenceEqual("rreq"u8)))
            {
                // The headers hold boxes themselves, and a label or a text among them is about the picture.
                if (kind[0] == 'j' && kind[1] == 'p' && !HasOnlyLooks(head[from..(int)length])) return null;
                output.Write(data, (int)at, (int)length);
            }
            else if (kind.SequenceEqual("jp2c"u8))
            {
                if (WithoutComments(head[from..(int)length]) is not { } picture) return null;
                BinaryPrimitives.WriteUInt32BigEndian(box, (uint)picture.Length + 8);
                kind.CopyTo(box[4..]);
                output.Write(box);
                output.Write(picture);
                hasPicture = true;
            }
            at += length;
        }
        return hasPicture ? output.ToArray() : null;
    }

    private static bool HasOnlyLooks(ReadOnlySpan<byte> boxes)
    {
        while (boxes.Length > 0)
        {
            if (boxes.Length < 8) return false;
            var length = BinaryPrimitives.ReadUInt32BigEndian(boxes);
            // The last one may reach to the end.
            if (length == 0) length = (uint)boxes.Length;
            if (length < 8 || length > boxes.Length || !Looks.Contains(System.Text.Encoding.Latin1.GetString(boxes.Slice(4, 4)))) return false;
            boxes = boxes[(int)length..];
        }
        return true;
    }

    /// <summary>Boxes that say how a picture looks: sizes, colors, and which part is clear.</summary>
    private static readonly HashSet<string> Looks = ["ihdr", "bpcc", "colr", "pclr", "cmap", "cdef", "res ", "cgrp", "opct", "creg"];

    /// <summary>Takes out the comments at the start of the picture data. Null when it is not built the way it should be.</summary>
    private static byte[]? WithoutComments(ReadOnlySpan<byte> data)
    {
        const ushort startOfTile = 0xFF90, comment = 0xFF64;
        if (!data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x4F, 0xFF, 0x51])) return null;
        using var output = new MemoryStream(data.Length);
        output.Write(data[..2]);
        for (var at = 2; at + 4 <= data.Length;)
        {
            var marker = BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
            if (marker == startOfTile)
            {
                var tiles = TilesWithoutComments(data[at..], out var usable);
                if (!usable) return null;
                output.Write(tiles);
                return output.ToArray();
            }
            var length = 2 + BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]);
            if (marker < 0xFF00 || length < 4 || at + length > data.Length) return null;
            if (marker != comment) output.Write(data.Slice(at, length));
            at += length;
        }
        return null;
    }

    /// <summary>
    /// The parts of the picture up to its end, without anything that follows. Null when one of them has a comment,
    /// because lengths in several places count it, or when they are not built the way they should be.
    /// </summary>
    private static ReadOnlySpan<byte> TilesWithoutComments(ReadOnlySpan<byte> data, out bool usable)
    {
        const ushort startOfTile = 0xFF90, startOfData = 0xFF93, endOfPicture = 0xFFD9, comment = 0xFF64;
        const int shortest = 14, headLength = 10;
        usable = false;
        for (var at = 0; ;)
        {
            var rest = data[at..];
            if (rest.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(rest) == endOfPicture)
            {
                usable = true;
                return data[..(at + 2)];
            }
            if (rest.Length == 0)
            {
                // Some programs leave out the end.
                usable = true;
                return data;
            }
            if (rest.Length < shortest || BinaryPrimitives.ReadUInt16BigEndian(rest) != startOfTile || BinaryPrimitives.ReadUInt16BigEndian(rest[2..]) != headLength) return default;
            var length = BinaryPrimitives.ReadUInt32BigEndian(rest[6..]);
            // Only the last one may leave its length open. It reaches to the end of the picture then.
            var isOpen = length == 0;
            if (isOpen) length = (uint)rest.Length;
            if (length < shortest || length > rest.Length) return default;
            var inside = 0;
            while (true)
            {
                if (inside + 2 > length) return default;
                var marker = BinaryPrimitives.ReadUInt16BigEndian(rest[inside..]);
                if (marker == startOfData) break;
                if (marker < 0xFF00 || marker == comment || inside + 4 > length) return default;
                var size = BinaryPrimitives.ReadUInt16BigEndian(rest[(inside + 2)..]);
                if (size < 2) return default;
                inside += 2 + size;
            }
            // Nobody can tell then whether what follows belongs to the picture.
            if (isOpen && rest[inside..].IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]) is var found and >= 0 && inside + found != rest.Length - 2) return default;
            at += (int)length;
        }
    }
}
