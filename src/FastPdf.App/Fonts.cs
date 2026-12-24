using System.Text;
using FastPdf.Engine;
using SkiaSharp;

namespace FastPdf.App;

/// <summary>Finds fonts of this computer for text that goes into a PDF, and puts that text on lines.</summary>
internal static class Fonts
{
    public const double LineHeight = 1.35, FirstBaseline = 1.0;

    private static readonly string[] Plain = ["Microsoft JhengHei", "Microsoft YaHei", "WenQuanYi Zen Hei", "Segoe UI", "Arial", "Segoe UI Symbol", "SimSun", "MingLiU_HKSCS"];
    private static readonly string[] Serif = ["Times New Roman", "PMingLiU", "SimSun", "MingLiU_HKSCS"];

    /// <summary>Names inside a PDF have no spaces and are often the English ones, while Windows may only know the Chinese one.</summary>
    private static readonly (string Start, string[] Families)[] Known =
    [
        ("microsoftjhenghei", ["Microsoft JhengHei"]), ("microsoftyahei", ["Microsoft YaHei"]), ("dfkaishu", ["DFKai-SB", "標楷體"]), ("dfkaisb", ["DFKai-SB", "標楷體"]),
        ("標楷體", ["DFKai-SB", "標楷體"]), ("pmingliu", ["PMingLiU"]), ("新細明體", ["PMingLiU"]), ("mingliu", ["MingLiU"]), ("細明體", ["MingLiU"]),
        ("simsun", ["SimSun"]), ("nsimsun", ["NSimSun"]), ("simhei", ["SimHei"]), ("kaiti", ["KaiTi"]), ("fangsong", ["FangSong"]),
        ("timesnewroman", ["Times New Roman"]), ("times", ["Times New Roman"]), ("arialnarrow", ["Arial Narrow"]), ("arial", ["Arial"]), ("helvetica", ["Arial"]),
        ("couriernew", ["Courier New"]), ("courier", ["Courier New"]), ("calibri", ["Calibri"]), ("cambria", ["Cambria"]), ("consolas", ["Consolas"]),
        ("verdana", ["Verdana"]), ("tahoma", ["Tahoma"]), ("georgia", ["Georgia"]), ("segoeui", ["Segoe UI"]), ("garamond", ["Garamond"]),
    ];

    private sealed record Face(SKTypeface Typeface, SKFont Measure, Lazy<FontData?> Data);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<(string Family, bool Bold), Face?> Faces = [];
    private static readonly Dictionary<(int Character, bool Bold), Face?> Fallbacks = [];

    /// <summary>Splits text into runs, each in a font that has all of its characters. A font like the original comes first.</summary>
    public static IReadOnlyList<FontRun> Choose(string text, string like, bool bold, bool serif)
    {
        lock (Gate)
        {
            string[] wanted = [.. Like(like), .. serif ? Serif : [], .. Plain];
            var runs = new List<FontRun>();
            var part = new StringBuilder();
            Face? face = null;
            void End()
            {
                if (part.Length > 0) runs.Add(new FontRun(part.ToString(), face!.Data.Value!, face.Measure.MeasureText(part.ToString()) / face.Measure.Size));
                part.Clear();
            }
            foreach (var rune in text.EnumerateRunes())
            {
                // Marks that only choose a variant of the character before them.
                if (rune.Value is >= 0xFE00 and <= 0xFE0F or 0x200B or 0x200D) continue;
                var character = Rune.IsControl(rune) ? ' ' : rune.Value;
                // A space goes with whatever comes before it.
                if (face is null || character != ' ' && !ReferenceEquals(face, FaceFor(character, wanted, bold)))
                {
                    End();
                    face = FaceFor(character, wanted, bold);
                }
                part.Append(char.ConvertFromUtf32(character));
            }
            End();
            return runs;
        }
    }

    private static Face FaceFor(int character, string[] wanted, bool bold)
    {
        foreach (var family in wanted)
            if (Named(family, bold) is { } face && face.Typeface.ContainsGlyph(character) && face.Data.Value is not null) return face;
        if (!Fallbacks.TryGetValue((character, bold), out var other))
        {
            var typeface = SKFontManager.Default.MatchCharacter(null, bold ? SKFontStyle.Bold : SKFontStyle.Normal, ["zh-Hant"], character);
            other = Fallbacks[(character, bold)] = typeface is null ? null : Named(typeface.FamilyName, bold);
        }
        if (other?.Data.Value is not null && other.Typeface.ContainsGlyph(character)) return other;
        throw new InvalidOperationException($"這台電腦沒有可以寫進 PDF 的字型能顯示「{char.ConvertFromUtf32(character)}」。");
    }

    private static Face? Named(string family, bool bold)
    {
        if (Faces.TryGetValue((family, bold), out var known)) return known;
        var typeface = SKFontManager.Default.MatchFamily(family, bold ? SKFontStyle.Bold : SKFontStyle.Normal);
        return Faces[(family, bold)] = typeface is null ? null : new Face(typeface,
            new SKFont(typeface, 1000) { Hinting = SKFontHinting.None, Subpixel = true, LinearMetrics = true }, new Lazy<FontData?>(() => Read(typeface)));
    }

    private static FontData? Read(SKTypeface typeface)
    {
        using var stream = typeface.OpenStream(out var index);
        if (stream is null || stream.Length is <= 0 or > 200_000_000) return null;
        var bytes = new byte[stream.Length];
        return stream.Read(bytes, bytes.Length) == bytes.Length ? FontData.FromFile($"{typeface.FamilyName}|{typeface.FontWeight}|{typeface.FontSlant}", bytes, index) : null;
    }

    private static IEnumerable<string> Like(string name)
    {
        // "ABCDEF+Name-Bold": the letters before the plus only say that the font is not complete.
        if (name.IndexOf('+') is 6) name = name[7..];
        var plain = string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        if (plain.Length == 0) return [];
        foreach (var (start, families) in Known)
            if (plain.StartsWith(start, StringComparison.Ordinal)) return families;
        return SKFontManager.Default.FontFamilies.Select(f => (Family: f, Plain: string.Concat(f.Where(char.IsLetterOrDigit)).ToLowerInvariant()))
            .Where(f => f.Plain.Length > 2 && plain.StartsWith(f.Plain, StringComparison.Ordinal)).OrderByDescending(f => f.Plain.Length).Select(f => f.Family).Take(1);
    }

    /// <summary>The name of the font that a run uses, for drawing it on the screen.</summary>
    public static string FamilyOf(FontRun run) => run.Font.Key.Split('|')[0];

    /// <summary>
    /// Breaks text into lines that fit the width. Lines break after spaces, and between Chinese characters.
    /// Returns the runs, and how high all lines are together.
    /// </summary>
    public static (IReadOnlyList<PlacedRun> Runs, double Height) Layout(string text, double size, bool bold, double width)
    {
        var runs = new List<PlacedRun>();
        var row = 0;
        foreach (var paragraph in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = new StringBuilder();
            var used = 0.0;
            void EndLine()
            {
                double x = 0;
                foreach (var run in Choose(line.ToString().TrimEnd(), "", bold, false))
                {
                    runs.Add(new PlacedRun(run, x, (FirstBaseline + row * LineHeight) * size));
                    x += run.Width * size;
                }
                line.Clear();
                used = 0;
                row++;
            }
            foreach (var word in Words(paragraph))
            {
                var needed = WidthOf(word.TrimEnd(), bold) * size;
                if (line.Length > 0 && used + needed > width) EndLine();
                // A word that is too long for a whole line breaks anywhere.
                foreach (var piece in needed > width ? word.EnumerateRunes().Select(r => r.ToString()) : [word])
                {
                    if (line.Length > 0 && used + WidthOf(piece.TrimEnd(), bold) * size > width) EndLine();
                    line.Append(piece);
                    used += WidthOf(piece, bold) * size;
                }
            }
            EndLine();
        }
        return (runs, row * LineHeight * size);
    }

    /// <summary>How wide a line is, in font sizes.</summary>
    public static double WidthOf(string text, bool bold) => Choose(text, "", bold, false).Sum(r => r.Width);

    private const string NotFirst = "，。、；：！？）」』】》〉”’…％%,.;:!?)]}", NotLast = "（「『【《〈“‘([{$＄";

    private static IEnumerable<string> Words(string text)
    {
        var word = new StringBuilder();
        Rune? before = null;
        foreach (var rune in text.EnumerateRunes())
        {
            if (before is { } b && MayBreak(b, rune))
            {
                yield return word.ToString();
                word.Clear();
            }
            word.Append(rune.ToString());
            before = rune;
        }
        if (word.Length > 0) yield return word.ToString();
    }

    private static bool MayBreak(Rune a, Rune b)
    {
        if (NotFirst.Contains(b.ToString(), StringComparison.Ordinal) || NotLast.Contains(a.ToString(), StringComparison.Ordinal) || Rune.IsWhiteSpace(b)) return false;
        return Rune.IsWhiteSpace(a) || a.Value >= 0x2E80 || b.Value >= 0x2E80;
    }
}
