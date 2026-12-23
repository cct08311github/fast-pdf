using System.Globalization;
using System.Text;

namespace FastPdf.App;

internal static class SafeText
{
    /// <summary>
    /// A file name without invisible characters. Such characters can reverse the text, so that
    /// "report[hidden]fdp.exe" would look like a PDF.
    /// </summary>
    public static string FileName(string path)
    {
        var name = Path.GetFileName(path);
        var clean = new StringBuilder(name.Length);
        foreach (var c in name)
            clean.Append(char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format ? '�' : c);
        return clean.ToString();
    }
}
