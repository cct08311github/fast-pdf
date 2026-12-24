using System.Text;

namespace FastPdf.Tests;

/// <summary>Writes small PDF files object by object, for what usual programs do not make.</summary>
internal static class MadeFile
{
    public static byte[] Stream(string dictionary, byte[] data) => [.. Encoding.Latin1.GetBytes($"<< {dictionary} /Length {data.Length} >>\nstream\n"), .. data, .. "\nendstream"u8];

    public static byte[] Pdf(SortedDictionary<int, byte[]> objects)
    {
        using var file = new MemoryStream();
        void Add(string text) => file.Write(Encoding.Latin1.GetBytes(text));
        Add("%PDF-1.7\n");
        var places = new Dictionary<int, long>();
        foreach (var (number, body) in objects)
        {
            places[number] = file.Length;
            Add($"{number} 0 obj\n");
            file.Write(body);
            Add("\nendobj\n");
        }
        var table = file.Length;
        Add($"xref\n0 1\n0000000000 65535 f \n");
        foreach (var (number, place) in places) Add($"{number} 1\n{place:D10} 00000 n \n");
        Add($"trailer\n<< /Size {objects.Keys.Max() + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return file.ToArray();
    }
}
