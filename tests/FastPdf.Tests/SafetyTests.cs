using System.Buffers.Binary;
using FastPdf.App;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Files that are damaged or changed on purpose, and what stays behind on the disk.</summary>
public sealed class SafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    [Fact]
    public void Helper_files_of_a_run_that_was_cut_off_are_removed()
    {
        string[] endings = [".tmp", ".tmp.json", ".tmp.extra", ".tmp.extra.json", ".tmp.marks", ".tmp.args"];
        var name = Path.Combine(Path.GetTempPath(), $"FastPdf-{Guid.NewGuid():N}");
        foreach (var ending in endings)
        {
            File.WriteAllText(name + ending, "contents");
            File.SetLastWriteTimeUtc(name + ending, DateTime.UtcNow.AddHours(-2));
        }
        var recent = $"{name}2.tmp";
        File.WriteAllText(recent, "in use");
        PdfDocument.RemoveOldTemporaryFiles();
        Assert.All(endings, e => Assert.False(File.Exists(name + e), e));
        Assert.True(File.Exists(recent));
        File.Delete(recent);
    }

    /// <summary>A minimal 64-bit library: only the parts of the header that matter here.</summary>
    private static byte[] Library(int length)
    {
        var file = new byte[length];
        new Random(1).NextBytes(file);
        "MZ"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(file.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x98), 0x20B);
        file.AsSpan(0x98 + 144, 8).Clear();
        return file;
    }

    [Fact]
    public void A_signature_does_not_change_the_fingerprint_but_everything_else_does()
    {
        const int length = 1003, padded = 1008, signature = 64, header = 0x98;
        var file = Library(length);
        var print = OriginalFiles.Fingerprint(file);
        Assert.Equal(64, print!.Length);

        var signed = new byte[padded + signature];
        file.CopyTo(signed, 0);
        signed.AsSpan(padded).Fill(7);
        BinaryPrimitives.WriteUInt32LittleEndian(signed.AsSpan(header + 144), padded);
        BinaryPrimitives.WriteUInt32LittleEndian(signed.AsSpan(header + 148), signature);
        signed[header + 64] ^= 1;
        Assert.Equal(print, OriginalFiles.Fingerprint(signed));

        // More data behind the signature.
        Assert.Null(OriginalFiles.Fingerprint([.. signed, 0]));
        BinaryPrimitives.WriteUInt32LittleEndian(signed.AsSpan(header + 144), 8);
        Assert.Null(OriginalFiles.Fingerprint(signed));

        for (var i = 0; i < length; i++)
        {
            if (i is >= header + 64 and < header + 68 or >= header + 144 and < header + 152) continue;
            file[i] ^= 1;
            Assert.NotEqual(print, OriginalFiles.Fingerprint(file));
            file[i] ^= 1;
        }
    }

    [Fact]
    public void Broken_libraries_have_no_fingerprint()
    {
        var file = Library(1000);
        for (var length = 0; length < 0x98 + 152; length++) Assert.Null(OriginalFiles.Fingerprint(file.AsSpan(0, length)));
        foreach (var start in new[] { -1, int.MinValue, int.MaxValue, 999, 0x81 })
        {
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x3C), start);
            Assert.Null(OriginalFiles.Fingerprint(file));
        }
        Assert.Null(OriginalFiles.Fingerprint(File.ReadAllBytes(Fixture("A.pdf"))));
    }

    [Fact]
    public async Task Damaged_files_can_be_used_without_ending_the_program()
    {
        var random = new Random(20261224);
        string[] numbers = ["0", "-1", "65535", "2147483647", "99999999999", "null", "9999 0 R", "3 0 R"];
        foreach (var name in new[] { "form.pdf", "features.pdf", "circle.pdf", "report.pdf", "shapes.pdf" })
            for (var i = 0; i < 25; i++)
            {
                var text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Fixture(name)));
                for (var k = 0; k < 6; k++)
                {
                    var number = System.Text.RegularExpressions.Regex.Match(text[random.Next(text.Length / 2)..], "[0-9]+").Value;
                    var at = text.IndexOf(number, StringComparison.Ordinal);
                    text = text[..at] + numbers[random.Next(numbers.Length)] + text[(at + number.Length)..];
                }
                var path = Path.Combine(_dir, "damaged.pdf");
                File.WriteAllBytes(path, System.Text.Encoding.Latin1.GetBytes(text));
                try
                {
                    var doc = await PdfDocument.OpenAsync(path);
                    try
                    {
                        await doc.GetOutlineAsync();
                        await doc.GetItemsAsync(0);
                        await doc.GetFieldsAsync(0);
                        await doc.GetContentAsync(0);
                        await doc.AddNoteAsync(0, (10, 10), "note", new PdfColor(1, 2, 3), "test");
                        await Engine.Word.WordExport.SaveAsync(doc, [0], new MemoryStream());
                        await doc.SaveAsAsync(Path.Combine(_dir, "saved.pdf"), overwrite: true);
                    }
                    finally { await doc.CloseAsync(); }
                }
                catch (Exception e) when (e is PdfOpenException or InvalidOperationException or IOException)
                {
                    // A clear error is the right answer to a damaged file.
                }
            }
    }
}
