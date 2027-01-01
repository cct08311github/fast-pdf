using System.Text;

namespace FastPdf.Engine.Word;

/// <summary>Letters that stand next to each other on one line, without a wide gap.</summary>
internal sealed class Segment(List<Glyph> glyphs)
{
    public List<Glyph> Glyphs { get; } = glyphs;
    public HashSet<int> Underlined { get; } = [];
    public double X { get; } = glyphs[0].X;
    public double Right { get; } = glyphs.Max(g => g.Right);
    public double Baseline { get; } = BaselineOf(glyphs, MainSize(glyphs));
    private static double BaselineOf(List<Glyph> glyphs, double size) =>
        glyphs.Where(g => g.Size == size).GroupBy(g => Math.Round(g.Baseline, 1)).MaxBy(g => g.Count())!.First().Baseline;
    public double Size { get; } = MainSize(glyphs);
    public double Top => Baseline - Size * 0.86;
    public double Bottom => Baseline + Size * 0.2;
    public double Width => Right - X;
    public double Middle => (X + Right) / 2;
    public string Text => string.Concat(Glyphs.Select(g => g.Text));

    /// <summary>1 for small letters above the line, such as footnote numbers, and -1 for small ones below it.</summary>
    public int Shift(Glyph glyph) => glyph.Size > Size * 0.85 || glyph.Text == " " ? 0 : Baseline - glyph.Baseline > Size * 0.12 ? 1 : glyph.Baseline - Baseline > Size * 0.06 ? -1 : 0;

    private static double MainSize(List<Glyph> glyphs) => glyphs.Where(g => g.Text != " ").GroupBy(g => g.Size).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault(glyphs[0].Size);
}

/// <summary>One line of text in one place. Wide gaps inside it become tabs.</summary>
internal sealed class TextLine(List<Segment> parts)
{
    public List<Segment> Parts { get; } = parts;
    public double X { get; } = parts[0].X;
    public double Right { get; } = parts[^1].Right;
    public double Baseline { get; } = parts[0].Baseline;
    public double Size { get; } = parts.MaxBy(p => p.Glyphs.Count)!.Size;
    public double Top => Parts.Min(p => p.Top);
    public double Bottom => Parts.Max(p => p.Bottom);
    public string Text => string.Join("\t", Parts.Select(p => p.Text));
    public bool Bold => Parts.All(p => p.Glyphs.All(g => g.Look.Bold || g.Text == " "));
}

internal static class Letters
{
    /// <summary>Between two letters of a list from an old printer.</summary>
    private const int MostSpaces = 500;

    public static bool IsAsian(char c) => c is >= '\u2E80' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFE30' and <= '\uFE4F' or >= '\uFF00' and <= '\uFFEF' or >= '\uD840' and <= '\uDFFF' or '「' or '」';
    public static bool IsAsian(string text) => text.Length > 0 && IsAsian(text[0]);

    /// <summary>Puts letters into lines, and splits lines at wide gaps.</summary>
    /// <param name="pitch">The width of all letters on pages like those of a line printer, which keep their empty places. Otherwise 0.</param>
    public static List<Segment> Segments(IEnumerable<Glyph> glyphs, IReadOnlyList<Rule> rules, double pitch = 0)
    {
        var upright = rules.Where(r => !r.IsLevel).ToList();
        var rows = new List<(double Baseline, double Size, List<Glyph> Glyphs)>();
        foreach (var glyph in Once(glyphs).OrderBy(g => g.Baseline).ThenBy(g => g.X))
        {
            var found = -1;
            for (var i = rows.Count - 1; i >= 0 && i >= rows.Count - 6 && found < 0; i--)
            {
                var row = rows[i];
                // Small letters above or below the line belong to it, such as footnote numbers.
                var reach = glyph.Size < row.Size * 0.8 || glyph.Size > row.Size * 1.25 ? 0.55 : 0.2;
                if (Math.Abs(row.Baseline - glyph.Baseline) <= Math.Max(glyph.Size, row.Size) * reach) found = i;
            }
            if (found < 0) rows.Add((glyph.Baseline, glyph.Size, [glyph]));
            else
            {
                rows[found].Glyphs.Add(glyph);
                if (glyph.Size > rows[found].Size * 1.25) rows[found] = (glyph.Baseline, glyph.Size, rows[found].Glyphs);
            }
        }
        var segments = new List<Segment>();
        foreach (var row in rows)
        {
            var part = new List<Glyph>();
            var rightmost = double.NegativeInfinity;
            var walls = upright.Where(r => r.Y1 < row.Baseline - row.Size * 0.3 && r.Y2 > row.Baseline - row.Size * 0.3).Select(r => r.X1).ToList();
            foreach (var glyph in row.Glyphs.OrderBy(g => g.X))
            {
                if (part.Count > 0)
                {
                    var last = part[^1];
                    // The same letter printed twice is how some programs make bold.
                    if (last.Text == glyph.Text && glyph.X - last.X < glyph.Size * 0.12 && glyph.Text != " ")
                    {
                        part[^1] = last with { Right = Math.Max(last.Right, glyph.Right), Look = last.Look with { Bold = true } };
                        rightmost = Math.Max(rightmost, glyph.Right);
                        continue;
                    }
                    var gap = glyph.X - rightmost;
                    var size = Math.Max(last.Size, glyph.Size);
                    if (gap > 0 && walls.Count > 0 && walls.Any(x => x > glyph.X - gap - 0.5 && x < glyph.X + 0.5)) Finish();
                    else if (pitch > 0)
                    {
                        for (var n = (int)Math.Min(MostSpaces, Math.Round((glyph.X - last.X) / pitch) - 1); n > 0; n--) part.Add(new Glyph(" ", glyph.X - n * pitch, glyph.X - (n - 1) * pitch, glyph.Baseline, last.Look));
                    }
                    else if (gap > size * 1.15) Finish();
                    else if (gap > size * 0.18 && last.Text != " " && glyph.Text != " " && !(IsAsian(last.Text) && IsAsian(glyph.Text)) && gap > size * (IsAsian(last.Text) || IsAsian(glyph.Text) ? 0.35 : 0.18))
                        part.Add(new Glyph(" ", last.Right, glyph.X, glyph.Baseline, last.Look));
                }
                if (part.Count == 0 && glyph.Text == " ") continue;
                part.Add(glyph);
                rightmost = Math.Max(rightmost, glyph.Text == " " ? glyph.X : glyph.Right);
            }
            Finish();

            void Finish()
            {
                while (part.Count > 0 && part[^1].Text is " " or "\u3000") part.RemoveAt(part.Count - 1);
                if (part.Count > 0) segments.Add(new Segment(part));
                part = [];
                rightmost = double.NegativeInfinity;
            }
        }
        // Lines that meet others are the edges of a cell, and do not underline its text.
        var free = rules.Where(r => r.IsLevel && !upright.Any(u => u.X1 > r.X1 - 1.5 && u.X1 < r.X2 + 1.5 && u.Y1 < r.Y1 + 1.5 && u.Y2 > r.Y1 - 1.5)).ToList();
        foreach (var segment in segments)
            foreach (var rule in free)
            {
                if (rule.X1 < segment.X - segment.Size * 3 && rule.X2 > segment.Right + segment.Size * 3 || rule.Width > segment.Size * 0.15 || rule.Y1 < segment.Baseline || rule.Y1 > segment.Baseline + segment.Size * 0.26) continue;
                for (var i = 0; i < segment.Glyphs.Count; i++)
                    if ((segment.Glyphs[i].X + segment.Glyphs[i].Right) / 2 is var middle && middle > rule.X1 && middle < rule.X2) segment.Underlined.Add(i);
            }
        return segments;
    }

    /// <summary>Leaves out letters that are covered by the same letter, such as shadows and thickened titles.</summary>
    private static List<Glyph> Once(IEnumerable<Glyph> glyphs)
    {
        const double cell = 4;
        var seen = new Dictionary<(string, int, int), int>();
        var result = new List<Glyph>();
        foreach (var glyph in glyphs)
        {
            int x = (int)Math.Floor(glyph.X / cell), y = (int)Math.Floor(glyph.Baseline / cell), found = -1;
            // Letters printed twice at almost the same place are found again later, where they show that the text is bold.
            for (var i = 0; i < 9 && found < 0 && glyph.Text != " "; i++)
                if (seen.TryGetValue((glyph.Text, x + i % 3 - 1, y + i / 3 - 1), out var at) && result[at] is var other && Math.Abs(other.Size - glyph.Size) < 0.6
                    && Math.Abs(other.X - glyph.X) < (glyph.Right - glyph.X) * 0.6 && Math.Abs(other.X - glyph.X) >= glyph.Size * 0.12 && Math.Abs(other.Baseline - glyph.Baseline) < glyph.Size * 0.25) found = at;
            // The last one is on top.
            if (found >= 0) result[found] = glyph;
            else
            {
                seen[(glyph.Text, x, y)] = result.Count;
                result.Add(glyph);
            }
        }
        return result;
    }

    /// <summary>Lines from segments that stand beside each other.</summary>
    public static List<TextLine> Lines(IEnumerable<Segment> segments)
    {
        var lines = new List<List<Segment>>();
        foreach (var segment in segments.OrderBy(s => s.Baseline).ThenBy(s => s.X))
        {
            var line = lines.Count > 0 ? lines[^1] : null;
            if (line is not null && Math.Abs(line[0].Baseline - segment.Baseline) < segment.Size * 0.35) line.Add(segment);
            else lines.Add([segment]);
        }
        return [.. lines.Select(l => new TextLine([.. l.OrderBy(s => s.X)]))];
    }

    /// <summary>The letters of the lines of one paragraph as runs.</summary>
    public static List<Run> Runs(IReadOnlyList<TextLine> lines, int skip, int tab = -1)
    {
        var runs = new List<Run>();
        var text = new StringBuilder();
        (TextLook Look, bool Underline, int Shift)? now = null;
        TextLook? latin = null, asian = null;
        for (var i = 0; i < lines.Count; i++)
        {
            for (var p = 0; p < lines[i].Parts.Count; p++)
            {
                var part = lines[i].Parts[p];
                var glyphs = part.Glyphs;
                for (var g = 0; g < glyphs.Count; g++)
                {
                    if (skip > 0) { skip--; continue; }
                    var glyph = glyphs[g];
                    // The gap between the bullet and its text.
                    if (text.Length == 0 && runs.Count == 0 && glyph.Text is " " or "\t") continue;
                    if (g == tab && p == 0 && i == 0) glyph = glyph with { Text = "\t" };
                    if (g == 0 && p == 0 && i > 0) Join(glyph.Text);
                    if (g == 0 && p > 0 && (text.Length > 0 || runs.Count > 0)) text.Append('\t');
                    var shift = part.Shift(glyph);
                    Add(shift == 0 ? glyph : glyph with { Look = glyph.Look with { Size = part.Size } }, part.Underlined.Contains(g), shift);
                }
            }
        }
        Flush();
        return runs;

        void Join(string next)
        {
            if (text.Length == 0 || next.Length == 0) return;
            var last = text[^1];
            if (last is ' ' or '\t' || IsAsian(last) || IsAsian(next)) return;
            if (last == '\u00AD' || last == '-' && text.Length > 1 && char.IsLetter(text[^2]) && char.IsLower(next[0])) text.Length--;
            else if (last != '-') text.Append(' ');
        }

        void Add(Glyph glyph, bool underline, int shift)
        {
            var neutral = glyph.Text is " " or "\t";
            var isAsian = IsAsian(glyph.Text);
            var font = glyph.Look.Font;
            var same = now is { } n && n.Underline == underline && (neutral || n.Shift == shift) && (neutral || n.Look.Size == glyph.Look.Size && n.Look.Bold == glyph.Look.Bold && n.Look.Italic == glyph.Look.Italic && n.Look.Color == glyph.Look.Color
                && n.Look.Back == glyph.Look.Back && (isAsian ? asian is null || asian.Font == font : latin is null || latin.Font == font));
            if (!same)
            {
                Flush();
                now = (glyph.Look, underline, shift);
            }
            if (!neutral)
            {
                if (isAsian) asian ??= glyph.Look;
                else latin ??= glyph.Look;
            }
            text.Append(glyph.Text);
        }

        void Flush()
        {
            if (now is { } n && text.Length > 0) runs.Add(new Run(text.ToString(), n.Look, latin, asian, n.Underline, n.Shift));
            text.Clear();
            (latin, asian) = (null, null);
        }
    }
}
