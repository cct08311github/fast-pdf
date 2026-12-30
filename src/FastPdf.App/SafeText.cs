using System.Globalization;
using System.Text;

namespace FastPdf.App;

internal static class SafeText
{
    /// <summary>
    /// A file name without invisible characters. Such characters can reverse the text, so that
    /// "report[hidden]fdp.exe" would look like a PDF.
    /// </summary>
    public static string FileName(string path) => Clean(Path.GetFileName(path), '�');

    /// <summary>One line of text from a document, such as a bookmark's title.</summary>
    public static string Line(string text) => Clean(text).Trim();

    /// <summary>Part of a line, with the spaces at both ends.</summary>
    public static string Clean(string text) => Clean(text, ' ');

    private static string Clean(string text, char replacement)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var c in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                clean.Append(replacement);
            else if (c.IsBmp) clean.Append((char)c.Value);
            else clean.Append(c.ToString());
        }
        return clean.ToString();
    }
}
