using System.Text;

namespace FastPdf.Engine;

/// <summary>
/// Text prepared for searching: full-width and half-width are the same, case does not matter, and spaces and line
/// breaks next to Chinese characters disappear. <see cref="Map"/> gives the original position of every character.
/// </summary>
internal sealed record FoldedText(string Text, int[] Map)
{
    private static readonly Lazy<Dictionary<char, string>> Table = new(() =>
        FoldingTable.Entries.Split('\0').ToDictionary(e => e[0], e => e[1..].ToLowerInvariant()));

    /// <summary>For comparing: case matters, and a raised or circled number is not the plain one.</summary>
    private static readonly Lazy<Dictionary<char, string>> ExactTable = new(() =>
        FoldingTable.Entries.Split('\0').Where(e => e[0] is not ('\u00B2' or '\u00B3' or '\u00B9'
            or >= '\u2070' and <= '\u209F' or >= '\u2460' and <= '\u24FF' or >= '\u3251' and <= '\u325F'
            or >= '\u3280' and <= '\u3289' or >= '\u32B1' and <= '\u32BF')).ToDictionary(e => e[0], e => e[1..]));

    public static string FoldQuery(string query)
    {
        var characters = query.EnumerateRunes().Select(r => (uint)r.Value).ToArray();
        return Fold(characters.Length, i => characters[i]).Text;
    }

    public static FoldedText Fold(int count, Func<int, uint> characterAt, bool exact = false)
    {
        var table = (exact ? ExactTable : Table).Value;
        var text = new StringBuilder(count);
        var map = new List<int>(count);
        var space = -1;
        var splitWord = false;
        for (var i = 0; i < count; i++)
        {
            var position = i;
            var code = characterAt(i);
            if (code == 0x02)
            {
                // PDFium's mark for a hyphen that splits a word at the end of a line.
                splitWord = true;
                continue;
            }
            if (code is >= 0xD800 and <= 0xDBFF && i + 1 < count && characterAt(i + 1) is >= 0xDC00 and <= 0xDFFF and var low)
            {
                code = 0x10000 + ((code - 0xD800) << 10) + (low - 0xDC00);
                i++;
            }
            if (code is 0 or 0xAD or 0xFFFE or 0xFEFF || !Rune.TryCreate(code, out var rune)) continue;
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                if (space < 0 && !splitWord) space = i;
                continue;
            }
            splitWord = false;
            var folded = rune.IsBmp && table.TryGetValue((char)code, out var replacement) ? replacement : (exact ? rune : Rune.ToLowerInvariant(rune)).ToString();
            if (space >= 0)
            {
                if (text.Length > 0 && !IsChinese(text[^1]) && !IsChinese(folded[0]))
                {
                    text.Append(' ');
                    map.Add(space);
                }
                space = -1;
            }
            var start = text.Length;
            text.Append(folded);
            for (var k = start; k < text.Length; k++) map.Add(position);
        }
        return new FoldedText(text.ToString(), [.. map]);
    }

    internal static bool IsChinese(uint c) =>
        c is >= 0x2E80 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF or >= 0x20000 and <= 0x3FFFF or >= 0xD800 and <= 0xDFFF;
}
