using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;

namespace FastPdf.App;

/// <summary>
/// Recognises the libraries that were built together with this program. The administrator step copies them to a place
/// from which every user's Outlook loads them, while they come from a folder that any program of the user can change.
/// </summary>
internal static class OriginalFiles
{
    private const int ChecksumOffset = 64, SignatureEntryOffset = 144, SmallestHeader = SignatureEntryOffset + 8;
    private const ushort Pe64 = 0x20B;

    /// <summary>Reads a library that lies next to the program. Fails when it is not the one from the build.</summary>
    public static byte[] Read(string name)
    {
        var expected = typeof(OriginalFiles).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == name)?.Value;
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
        // The caller writes these bytes and does not read the file again, so it cannot be exchanged in between.
        return expected is { Length: 64 } && string.Equals(expected, Fingerprint(bytes), StringComparison.OrdinalIgnoreCase)
            ? bytes
            : throw new InvalidDataException($"{name} is not the original file.");
    }

    /// <summary>
    /// The SHA-256 of a 64-bit library without the parts that a digital signature adds or changes, so that a company
    /// can sign the files. tools/pack.ps1 does the same. Null when it is not such a library.
    /// </summary>
    public static string? Fingerprint(ReadOnlySpan<byte> file)
    {
        if (file.Length < 0x40 || file[0] != 'M' || file[1] != 'Z') return null;
        var start = BinaryPrimitives.ReadInt32LittleEndian(file[0x3C..]);
        if (start < 0 || start > file.Length - 24 - SmallestHeader || !file[start..].StartsWith("PE\0\0"u8)) return null;
        var header = start + 24;
        if (BinaryPrimitives.ReadUInt16LittleEndian(file[header..]) != Pe64) return null;

        var entry = file.Slice(header + SignatureEntryOffset, 8);
        uint at = BinaryPrimitives.ReadUInt32LittleEndian(entry), size = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
        var end = file.Length;
        if (at != 0 || size != 0)
        {
            // Signatures are the last thing in a file. Anything else could hide something behind them.
            if (at < header + SmallestHeader || (ulong)at + size != (ulong)file.Length) return null;
            end = (int)at;
        }
        // Signing first fills the file up to a multiple of eight.
        var plain = new byte[(end + 7) & ~7];
        file[..end].CopyTo(plain);
        plain.AsSpan(header + ChecksumOffset, 4).Clear();
        plain.AsSpan(header + SignatureEntryOffset, 8).Clear();
        return Convert.ToHexString(SHA256.HashData(plain));
    }
}
