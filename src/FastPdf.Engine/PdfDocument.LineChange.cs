using System.Runtime.InteropServices;
using System.Text;

namespace FastPdf.Engine;

public sealed partial class PdfDocument
{
    /// <summary>
    /// Works out how the text operators of a line have to change. The start and the end of the line keep their own
    /// characters and spacing. New characters use codes that the page already has for the same font. The others come from
    /// other fonts, which have to be in the file first: see <see cref="Missing"/>.
    /// </summary>
    private sealed class LineChange(PdfDocument document, TextLine line, string text, FontChooser fonts)
    {
        /// <summary>
        /// The characters of an operator. Codes is null when they cannot be told apart. Lead and Tail move the text before
        /// its first and after its last character.
        /// </summary>
        private sealed record Glyphs(DrawOperator Operator, IReadOnlyList<Glyph>? Codes, double Lead, IReadOnlyList<TextElement> Tail);

        /// <summary>One character code. Before moves it, in thousandths of the font size, as in the file.</summary>
        private sealed record Glyph(byte[] Code, uint Unicode, double Before);

        private sealed class FontCodes
        {
            public Dictionary<uint, byte[]> Codes { get; } = [];
            public Dictionary<uint, double> Widths { get; } = [];
        }

        private readonly Dictionary<nint, FontCodes> _fonts = [];

        /// <summary>How many bytes a character code has in each font. 0 is unknown.</summary>
        private readonly Dictionary<nint, int> _codeSizes = [];
        private nint _page;
        private ContentStream _content = null!;

        /// <summary>The added text at the end of the page, once it is there.</summary>
        private DrawOperator[]? _ready;
        private int _used;

        /// <summary>How many runs each choice of fonts gave. A choice can leave characters out, so lengths do not tell.</summary>
        private readonly List<int> _groups = [];
        private int _group;
        private nint[] _objects = [];
        private Dictionary<nint, ObjectCharacters> _characters = [];

        /// <summary>The only place that may look different afterwards.</summary>
        public PageRect Area { get; private set; } = line.Bounds;

        /// <summary>Text for which the file needs other fonts. Empty until <see cref="Apply"/> has run once.</summary>
        public List<FontRun> Missing { get; } = [];

        public void Apply(nint page, ContentStream content)
        {
            (_page, _content, _used, _group) = (page, content, 0, 0);
            _fonts.Clear();
            _codeSizes.Clear();
            if (Missing.Count > 0) _ready = [.. content.Texts.TakeLast(Missing.Count)];
            else _groups.Clear();
            _objects = [.. ObjectsOf(_page).Where(o => Native.FPDFPageObj_GetType(o) == Native.ObjectText)];
            var textPage = Native.FPDFText_LoadPage(_page);
            if (textPage == 0) throw new ContentChangeException(NotSafe);
            try { _characters = CharactersOf(textPage); }
            finally { Native.FPDFText_ClosePage(textPage); }

            var (start, end, insert) = Difference(line.Text, text);
            var removed = line.Map[start..end].Where(m => m.Part >= 0).Distinct().ToHashSet();
            // New text goes where the old text was, or else right behind the character before it.
            (int Part, int Char) place = (0, 0);
            if (removed.Count > 0) place = removed.OrderBy(m => m.Part).ThenBy(m => m.Char).First();
            else if (line.Map[..start].Any(m => m.Part >= 0))
            {
                var last = line.Map[..start].Last(m => m.Part >= 0);
                place = (last.Part, last.Char + 1);
            }

            var shift = 0.0;
            for (var i = 0; i < line.Parts.Length; i++)
            {
                var gone = removed.Where(m => m.Part == i).Select(m => m.Char).ToHashSet();
                var here = i == place.Part && insert.Length > 0 ? place.Char : -1;
                if (gone.Count == 0 && here < 0 && Math.Abs(shift) < 0.001) continue;
                shift = Rewrite(line.Parts[i], gone, here, insert, shift);
            }

            var display = Invert(document.DisplayMatrix(page, line.Page));
            var first = line.Parts[0].Matrix;
            var length = Math.Sqrt(first.A * first.A + first.B * first.B);
            var (ox, oy) = display.Map(0, 0);
            var (dx, dy) = display.Map(first.A / length * Math.Max(0, shift), first.B / length * Math.Max(0, shift));
            var pad = line.FontSize * 0.35;
            var b = line.Bounds;
            Area = new PageRect(b.X + Math.Min(0, dx - ox) - pad, b.Y + Math.Min(0, dy - oy) - pad,
                b.Width + Math.Abs(dx - ox) + 2 * pad, b.Height + Math.Abs(dy - oy) + 2 * pad);
        }

        /// <summary>The part of the old text that goes, and what comes in its place.</summary>
        internal static (int Start, int End, string Insert) Difference(string old, string now)
        {
            var start = 0;
            while (start < old.Length && start < now.Length && old[start] == now[start]) start++;
            if (start > 0 && char.IsHighSurrogate(old[start - 1])) start--;
            var tail = 0;
            while (tail < old.Length - start && tail < now.Length - start && old[^(tail + 1)] == now[^(tail + 1)]) tail++;
            if (tail > 0 && char.IsLowSurrogate(old[^tail])) tail--;
            return (start, old.Length - tail, now[start..(now.Length - tail)]);
        }

        /// <summary>Returns how far the rest of the line has to move, in the page's units.</summary>
        private double Rewrite(TextPart part, HashSet<int> gone, int insertAt, string insert, double shift)
        {
            var glyphs = Read(part.Index);
            var state = glyphs.Operator.State;
            var scale = Math.Sqrt(part.Matrix.A * part.Matrix.A + part.Matrix.B * part.Matrix.B);
            var lead = shift / scale;
            var result = new List<TextElement>();
            double Units(double distance) => -distance * 1000 / part.Size;
            void Move(double distance) { if (Math.Abs(distance) > 1e-6) result.Add(new TextElement(null, Units(distance))); }
            Move(lead);

            if (gone.Count == 0 && insertAt < 0)
            {
                result.AddRange(glyphs.Operator.Text);
                Move(-lead);
                _content.Replace(glyphs.Operator, result, textChanged: false);
                return shift;
            }

            // Replacement text that the resources hold cannot be taken out of the page.
            if (glyphs.Operator.NamedProperties && HasReplacementText(_objects[part.Index])) throw new ContentChangeException(NotSafe);

            // Do not retype a supplementary character when the source codes are ambiguous.
            if (glyphs.Codes is null && part.Text.Any(char.IsSurrogate)) throw new ContentChangeException(NotSafe);
            var codes = FontOf(part.Index);
            var font = FontHandleOf(part);
            double Advance(byte[] code, uint unicode) =>
                WidthOf(codes, font, unicode) * part.Size + state.CharSpace + (code is [32] ? state.WordSpace : 0);

            double at = 0, old = 0;
            var missing = new StringBuilder();
            void AddMissing()
            {
                if (missing.Length == 0) return;
                var name = FontNameOf(font);
                var weight = Native.FPDFFont_GetWeight(font);
                var bold = weight >= 600 || name.Contains("bold", StringComparison.OrdinalIgnoreCase);
                var serif = (Native.FPDFFont_GetFlags(font) & 2) != 0;
                if (state.Font.Length == 0) throw new ContentChangeException(NotSafe);
                if (_ready is null)
                {
                    var runs = fonts(missing.ToString(), name, bold, serif);
                    _groups.Add(runs.Count);
                    Missing.AddRange(runs);
                }
                for (var left = _groups[_group++]; left > 0; left--, _used++)
                {
                    var run = Missing[_used];
                    at += run.Width * part.Size + run.Text.EnumerateRunes().Count() * state.CharSpace;
                    if (_ready is null) continue;
                    var source = _ready[_used];
                    result.Add(new TextElement(null, 0, FormattableString.Invariant($"{source.State.Font.Split(' ')[0]} {part.Size:0.#####} Tf")));
                    result.AddRange(source.Text.Where(e => e.Text is not null));
                    result.Add(new TextElement(null, 0, state.Font));
                }
                missing.Clear();
            }
            void Insert()
            {
                foreach (var rune in insert.EnumerateRunes())
                {
                    if (glyphs.Codes is null || !codes.Codes.TryGetValue((uint)rune.Value, out var code))
                    {
                        missing.Append(rune.ToString());
                        continue;
                    }
                    AddMissing();
                    result.Add(new TextElement(code, 0));
                    at += Advance(code, (uint)rune.Value);
                }
            }

            // Room that follows inserted text has to stay behind it.
            void Room(double move)
            {
                if (move == 0) return;
                AddMissing();
                result.Add(new TextElement(null, move));
                at -= move / 1000 * part.Size;
            }

            if (glyphs.Lead != 0) result.Add(new TextElement(null, glyphs.Lead));
            if (glyphs.Codes is { } list)
            {
                // After a deletion, only one of the two rooms around it stays in front of the next character.
                double? kept = null;
                for (var i = 0; i < list.Count; i++)
                {
                    old += -list[i].Before / 1000 * part.Size + Advance(list[i].Code, list[i].Unicode);
                    if (gone.Contains(i))
                    {
                        if (gone.Contains(i - 1)) continue;
                        var next = i + 1;
                        while (gone.Contains(next)) next++;
                        // Replaced text keeps the room on both sides. Otherwise the larger one stays.
                        if (i == insertAt) Room(list[i].Before);
                        else if (next < list.Count) kept = Math.Min(list[i].Before, list[next].Before);
                    }
                    if (i == insertAt) Insert();
                    if (gone.Contains(i)) continue;
                    Room(kept ?? list[i].Before);
                    kept = null;
                    AddMissing();
                    result.Add(new TextElement(list[i].Code, 0));
                    at += Advance(list[i].Code, list[i].Unicode);
                }
                if (insertAt >= list.Count) Insert();
                AddMissing();
            }
            else
            {
                // The codes are unclear, so the whole part is typed again.
                var runes = part.Text.EnumerateRunes().ToArray();
                if (runes.Where((x, i) => x.Value == 0xFFFD && !gone.Contains(i)).Any()) throw new ContentChangeException(NotSafe);
                // Typing again would lose the room between the characters that stay.
                var inside = glyphs.Operator.Text.SkipWhile(IsRoom).Reverse().SkipWhile(IsRoom);
                if (runes.Where((_, i) => !gone.Contains(i)).Any() && inside.Any(e => e.Text is null && e.Move != 0)) throw new ContentChangeException(NotSafe);
                old = LengthOf(part, scale);
                for (var i = 0; i < runes.Length; i++)
                {
                    if (i == insertAt) Insert();
                    if (!gone.Contains(i)) missing.Append(runes[i].ToString());
                }
                if (insertAt >= runes.Length) Insert();
                AddMissing();
            }
            // Whatever follows in the file starts where it always did.
            Move(old - at - lead);
            result.AddRange(glyphs.Tail);
            _content.Replace(glyphs.Operator, result);
            return shift + (at - old) * scale;
        }

        private static unsafe bool HasReplacementText(nint obj)
        {
            var count = Native.FPDFPageObj_CountMarks(obj);
            for (var i = 0; i < count; i++)
                if (Native.FPDFPageObjMark_GetParamStringValue(Native.FPDFPageObj_GetMark(obj, new CULong((nuint)i)), "ActualText", null, new CULong(0), out _) != 0) return true;
            return false;
        }

        /// <summary>From the page that is open now. PDFium can let go of a font together with the page it was read from.</summary>
        private nint FontHandleOf(TextPart part) => Native.FPDFTextObj_GetFont(_objects[part.Index]);

        private double LengthOf(TextPart part, double scale)
        {
            var list = _characters[_objects[part.Index]];
            var (first, last) = (list[0], list[^1]);
            var along = ((last.X - first.X) * part.Matrix.A + (last.Y - first.Y) * part.Matrix.B) / (scale * scale);
            return along + GlyphWidth(FontHandleOf(part), last.Unicode) * part.Size;
        }

        private static double GlyphWidth(nint font, uint unicode) =>
            Native.FPDFFont_GetGlyphWidth(font, unicode, 1000, out var width) != 0 && width > 0 ? width / 1000 : 0.5;

        private static double WidthOf(FontCodes codes, nint font, uint unicode) =>
            codes.Widths.TryGetValue(unicode, out var width) ? width : GlyphWidth(font, unicode);

        private static bool IsRoom(TextElement e) => e.Text is null or { Length: 0 };

        private Glyphs Read(int index)
        {
            var op = _content.Texts[index];
            var lead = op.Text.TakeWhile(IsRoom).Sum(e => e.Move);
            // Kept as it is, because PDFium leaves out the room before an empty text at the end.
            TextElement[] tail = op.Text.All(IsRoom) ? [] : [.. op.Text.Reverse().TakeWhile(IsRoom).Reverse()];
            var unclear = new Glyphs(op, null, lead, tail);
            if (!_characters.TryGetValue(_objects[index], out var characters)) return unclear;
            if (characters.HasSplitPair) throw new ContentChangeException(NotSafe);
            CheckDirection(index, characters);
            var size = CodeSizeOf(op, characters);
            if (size == 0) return unclear;
            var usual = CodeSizeOf(index);
            if (usual != Mixed && usual != size) return unclear;
            if (usual == Mixed && AmbiguousPairs(size, characters)) return unclear;
            var glyphs = new List<Glyph>();
            var before = 0.0;
            foreach (var element in op.Text)
            {
                if (element.Text is not { } bytes)
                {
                    if (glyphs.Count > 0) before += element.Move;
                    continue;
                }
                for (var i = 0; i < bytes.Length; i += size)
                {
                    glyphs.Add(new Glyph(bytes[i..(i + size)], characters[glyphs.Count].Unicode, before));
                    before = 0;
                }
            }
            return new Glyphs(op, glyphs, lead, tail);
        }

        private const int Mixed = -1;

        // A pair at the same origin can be a single wide code or two overlapping
        // narrow ones. Such a run needs evidence from other text in the same font.
        private static bool AmbiguousPairs(int size, ObjectCharacters characters) =>
            size == 2 && characters.TrueForAll(c => c.Unicode > 0xFFFF);

        /// <summary>The size with which each character of an operator has its own code, or 0.</summary>
        private static int CodeSizeOf(DrawOperator op, ObjectCharacters characters)
        {
            if (characters.HasSplitPair) return 0;
            var total = op.Text.Sum(e => e.Text?.Length ?? 0);
            var size = characters.Count == total ? 1 : characters.Count * 2 == total ? 2 : 0;
            if (size == 0 || op.Text.Any(e => e.Text is { } t && t.Length % size != 0)) return 0;
            // One code can stand for several letters, such as fi. They are all in the same place, and the count says nothing.
            for (var i = 1; i < characters.Count; i++)
                if (Math.Abs(characters[i].X - characters[i - 1].X) + Math.Abs(characters[i].Y - characters[i - 1].Y) < 1e-4) return 0;
            return size;
        }

        /// <summary>
        /// Nearly all fonts have codes of one size, so the whole page tells more than a single operator. Older Chinese
        /// and Japanese fonts use one byte for a Latin letter and two for the rest.
        /// </summary>
        private int CodeSizeOf(int index)
        {
            var font = Native.FPDFTextObj_GetFont(_objects[index]);
            if (_codeSizes.TryGetValue(font, out var known)) return known;
            var counts = new int[3];
            for (var i = 0; i < _objects.Length; i++)
            {
                if (Native.FPDFTextObj_GetFont(_objects[i]) != font || !_characters.TryGetValue(_objects[i], out var characters)) continue;
                var size = CodeSizeOf(_content.Texts[i], characters);
                if (!AmbiguousPairs(size, characters)) counts[size] += characters.Count;
            }
            return _codeSizes[font] = (counts[1], counts[2]) switch { (0, 0) => 0, var (one, two) when one >= 3 * two => 1, var (one, two) when two >= 3 * one => 2, _ => Mixed };
        }

        /// <summary>Text that runs down or to the left is not supported.</summary>
        private void CheckDirection(int index, List<(uint Unicode, double X, double Y)> characters)
        {
            var m = MatrixOf(_objects[index]);
            Native.FPDFTextObj_GetFontSize(_objects[index], out var size);
            var length = Math.Sqrt(m.A * m.A + m.B * m.B);
            for (var i = 1; i < characters.Count; i++)
            {
                var (dx, dy) = (characters[i].X - characters[i - 1].X, characters[i].Y - characters[i - 1].Y);
                var along = (dx * m.A + dy * m.B) / length;
                var across = Math.Abs(dy * m.A - dx * m.B) / length;
                if (across > 0.3 * size * length || along < -0.5 * size * length) throw new ContentChangeException(NotSafe);
            }
            if (characters.Any(c => c.Unicode is >= 0x590 and < 0x900)) throw new ContentChangeException(NotSafe);
        }

        /// <summary>The codes and widths of all characters that the page shows in the font of this object.</summary>
        private FontCodes FontOf(int index)
        {
            var font = Native.FPDFTextObj_GetFont(_objects[index]);
            if (_fonts.TryGetValue(font, out var known)) return known;
            var result = new FontCodes();
            var unclear = new HashSet<uint> { 0, 0xFFFD, 0xFFFE, 0xFFFF };
            for (var i = 0; i < _objects.Length; i++)
            {
                if (Native.FPDFTextObj_GetFont(_objects[i]) != font || !_characters.TryGetValue(_objects[i], out var characters)) continue;
                Glyphs glyphs;
                try { glyphs = Read(i); }
                catch (ContentChangeException) { continue; }
                if (glyphs.Codes is not { } list) continue;
                var m = MatrixOf(_objects[i]);
                Native.FPDFTextObj_GetFontSize(_objects[i], out var size);
                var state = glyphs.Operator.State;
                for (var c = 0; c < list.Count; c++)
                {
                    var glyph = list[c];
                    if (unclear.Contains(glyph.Unicode)) continue;
                    if (result.Codes.TryGetValue(glyph.Unicode, out var other) && !other.AsSpan().SequenceEqual(glyph.Code))
                    {
                        // Two codes for one character: either works for the eye only if they look the same, which is unknown.
                        unclear.Add(glyph.Unicode);
                        result.Codes.Remove(glyph.Unicode);
                        continue;
                    }
                    result.Codes[glyph.Unicode] = glyph.Code;
                    if (c + 1 >= list.Count || size <= 0) continue;
                    var along = ((characters[c + 1].X - characters[c].X) * m.A + (characters[c + 1].Y - characters[c].Y) * m.B) / (m.A * m.A + m.B * m.B);
                    var width = (along - state.CharSpace - (glyph.Code is [32] ? state.WordSpace : 0)) / size + list[c + 1].Before / 1000;
                    if (width is > 0 and < 5) result.Widths.TryAdd(glyph.Unicode, width);
                }
            }
            return _fonts[font] = result;
        }
    }
}
