using System.Text.RegularExpressions;

namespace FastPdf.Engine.Word;

/// <summary>Puts lines of text together into paragraphs.</summary>
internal static partial class Paragraphs
{
    private const string Bullets = "•●○■□◆◇▪▫‧·➢►▶✓✔\uF0B7\uF0A7\uF06C\uF06E\uF075\uF0D8\uF0FC";

    [GeneratedRegex(@"^(\(?[0-9]{1,3}[.)、]|[0-9]{1,2}(\.[0-9]{1,2}){1,3}\.?|[（(][一二三四五六七八九十0-9]{1,3}[)）]|[一二三四五六七八九十]{1,3}、|第[一二三四五六七八九十百0-9]{1,4}[章節條款項]|[a-zA-Z][.)]|[①-⑳])(?=\s|\t|$|[^0-9.,])")]
    private static partial Regex Marker { get; }

    public static bool IsMarker(string text) => text.Length > 0 && (text.Length == 1 && Bullets.Contains(text[0]) || Marker.Match(text) is { Success: true } m && m.Length == text.Length);

    /// <summary>Whether a text starts with a number of a list or a chapter.</summary>
    public static bool HasMarker(string text) => Marker.IsMatch(text);

    private static bool IsBullet(TextLine line)
    {
        var text = line.Text;
        if (text.Length < 2 || text.AsSpan(1).Trim().IsEmpty) return false;
        if (text[0] is '□' or '■' or '✓' or '✔' or '\uF0FC') return false;
        if (Bullets.Contains(text[0])) return true;
        // A minus sign and a value in a neighbouring column are not list markers.
        return text[0] is '-' or '–' or '—' && text[1] is ' ' or '\t' && !char.IsDigit(text.AsSpan(1).TrimStart()[0]);
    }

    /// <param name="lines">Lines from top to bottom, all in the same column.</param>
    /// <param name="left">The left edge of the place that the text stands in.</param>
    /// <param name="right">The right edge of it.</param>
    /// <param name="inCell">Whether the place is a cell of a table, where lines need not be full.</param>
    /// <param name="given">The alignment, when it is already known.</param>
    public static List<Paragraph> Build(List<TextLine> lines, double left, double right, bool inCell = false, Alignment? given = null)
    {
        var result = new List<Paragraph>();
        if (lines.Count == 0) return result;
        var leading = Leading(lines);
        var group = new List<TextLine>();
        var bottom = lines[0].Top;
        foreach (var line in lines)
        {
            if (group.Count > 0 && Begins(group, line)) Finish();
            group.Add(line);
        }
        Finish();
        return result;

        bool Begins(List<TextLine> before, TextLine line)
        {
            var last = before[^1];
            double size = last.Size, step = line.Baseline - last.Baseline;
            if (Math.Abs(line.Size - size) > size * 0.12) return true;
            if (step > Math.Max(leading.GetValueOrDefault(Key(size), size * 1.3) * 1.25, size * 1.35)) return true;
            if (before.Count > 1 && step > (last.Baseline - before[^2].Baseline) * 1.25 + 0.5) return true;
            if (IsBullet(line) || Marker.IsMatch(line.Text)) return true;
            if (line.Parts.Count > 1 || last.Parts.Count > 1 && !(before.Count == 1 && IsMarker(last.Parts[0].Text))) return true;
            // Program code keeps its lines.
            if (Coded(line)) return true;
            if (last.Bold != line.Bold && (before.All(l => l.Bold) || line.Bold)) return true;
            if (Centered(last) && Centered(line)) return false;
            // The first word of this line would have fitted on the line before, so the writer ended that line.
            var word = 0;
            var glyphs = line.Parts[0].Glyphs;
            while (word < glyphs.Count - 1 && !Letters.IsAsian(glyphs[word].Text) && glyphs[word + 1].Text != " " && !Letters.IsAsian(glyphs[word + 1].Text)) word++;
            var needed = glyphs[word].Right - line.X + (Letters.IsAsian(glyphs[0].Text) ? size : size * 0.3);
            var edge = inCell ? right - 3 : right;
            if (last.Right + needed < edge - size * 0.4) return true;
            // An indented line after lines that are not indented.
            var usual = before.Count > 1 ? before[1].X : left;
            return line.X > usual + size * 0.8 && line.X > last.X + size * 0.8 && !(before.Count == 1 && (IsBullet(last) || Marker.IsMatch(last.Text)));
        }

        static bool Coded(TextLine line) => FontNames.Find(line.Parts[0].Glyphs[0].Look, false) == "Courier New" && FontNames.Find(line.Parts[^1].Glyphs[^1].Look, false) == "Courier New";

        bool Centered(TextLine line) => Math.Abs((line.X + line.Right) / 2 - (left + right) / 2) < 3 && line.X - left > line.Size && right - line.Right > line.Size;

        void Finish()
        {
            if (group.Count == 0) return;
            var first = group[0];
            var size = first.Size;
            var bullet = !inCell && IsBullet(first);
            var height = group.Count > 1 ? (group[^1].Baseline - first.Baseline) / (group.Count - 1) : Math.Min(leading.GetValueOrDefault(Key(size), size * 1.35), size * 1.6);
            height = Math.Max(height, size * 1.05);
            var alignment = given ?? Align();
            double edge = left, firstLine = 0;
            var tab = -1;
            if (alignment is Alignment.Left or Alignment.Justified)
            {
                var marker = Marker.Match(first.Text);
                var marked = bullet || marker.Success;
                // A number and a wide space before the text is a list, where the text of all lines starts at the same place.
                var glyphs = first.Parts[0].Glyphs;
                if (!bullet && marker.Success && marker.Length + 1 < glyphs.Count && glyphs[marker.Length] is { Text: " " } space && glyphs[marker.Length + 1].X - space.X > size * 0.35) tab = marker.Length;
                if (!marked && glyphs.TakeWhile(g => char.IsDigit(g.Text[0])).Count() is > 0 and < 3 and var digits && digits + 1 < glyphs.Count && glyphs[digits].Text == " " && glyphs[digits + 1].X - glyphs[digits].X > size * 0.6)
                    (marked, tab) = (true, digits);
                if (group.Count > 1) edge = group.Skip(1).Min(l => l.X);
                else if (marked && first.Parts.Count > 1) edge = first.Parts[1].X;
                else if (tab > 0) edge = glyphs[tab + 1].X;
                else if (bullet) edge = AfterBullet(first);
                else edge = first.X;
                firstLine = first.X - edge;
            }
            var paragraph = new Paragraph
            {
                Area = new PageRect(group.Min(l => l.X), first.Top, group.Max(l => l.Right) - group.Min(l => l.X), group[^1].Bottom - first.Top),
                Runs = Letters.Runs(group, bullet ? 1 : 0, tab), Alignment = alignment, Left = Math.Max(0, edge - left), Right = alignment == Alignment.Right && inCell ? Math.Max(0, right - group.Max(l => l.Right)) : 0, FirstLine = Math.Abs(firstLine) < 1 ? 0 : firstLine,
                LineHeight = height, Bullet = bullet, LineCount = group.Count, Tabs = inCell || group.Count > 1 || bullet ? [] : [.. first.Parts.Skip(1).Select(p => right - p.Right < 3 ? (right - left, true) : (p.X - left, false))], EndsFull = group[^1].Right > right - size * 1.2,
            };
            // Letters of another font can be a little wider. A single line may then stick out instead of breaking.
            var width = first.Right - first.X;
            if (group.Count == 1 && width > (right - left) * 0.8)
            {
                var room = width * (inCell ? 0.12 : 0.06);
                if (alignment is not Alignment.Right) paragraph.Right = -room;
                if (alignment is Alignment.Right or Alignment.Center) paragraph.Left = -room;
            }
            // The letters stand in the lower part of a line, so the line itself starts a little above them.
            var top = first.Baseline - height * 0.8;
            paragraph.Before = Math.Max(0, result.Count == 0 ? 0 : top - bottom);
            bottom = group[^1].Baseline + height * 0.2;
            result.Add(paragraph);
            group.Clear();

            Alignment Align()
            {
                if (group.All(Centered) || inCell && group.All(l => Math.Abs(l.X - left - (right - l.Right)) < 4 && l.X - left > 6)) return Alignment.Center;
                if (group.All(l => right - l.Right < (inCell ? 9 : 2) && l.X - left > (inCell ? 12 : (right - left) * 0.3))) return Alignment.Right;
                return group.Count > 1 && group.SkipLast(1).All(l => right - l.Right < 1.5) ? Alignment.Justified : Alignment.Left;
            }
        }
    }

    private static double AfterBullet(TextLine line)
    {
        var glyphs = line.Parts[0].Glyphs;
        var next = glyphs.FindIndex(1, g => g.Text is not (" " or "\t"));
        return next > 0 ? glyphs[next].X : line.X;
    }

    private static int Key(double size) => (int)Math.Round(size);

    /// <summary>The usual distance between lines for each size of letters.</summary>
    private static Dictionary<int, double> Leading(List<TextLine> lines)
    {
        var steps = new Dictionary<int, List<double>>();
        for (var i = 1; i < lines.Count; i++)
        {
            var step = lines[i].Baseline - lines[i - 1].Baseline;
            if (Math.Abs(lines[i].Size - lines[i - 1].Size) > 0.6 || step < lines[i].Size || step > lines[i].Size * 2.6) continue;
            if (!steps.TryGetValue(Key(lines[i].Size), out var list)) steps[Key(lines[i].Size)] = list = [];
            list.Add(step);
        }
        // The smaller distances are the ones inside paragraphs.
        return steps.ToDictionary(s => s.Key, s => s.Value.Order().ElementAt(s.Value.Count / 4));
    }
}
