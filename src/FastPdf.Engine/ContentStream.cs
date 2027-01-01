using System.Globalization;
using System.Text;

namespace FastPdf.Engine;

/// <summary>One part of a text operator: a piece of text, a number that moves the next piece, or a change to another font.</summary>
internal readonly record struct TextElement(byte[]? Text, double Move, string? Font = null);

/// <summary>The graphics settings that matter when an operator is moved or its width is calculated.</summary>
/// <param name="Space">The instruction that chose the color space of the fill, when one did.</param>
/// <param name="Pattern">The fill is a pattern, which is placed on the page and not on what it paints.</param>
internal sealed record DrawState(double CharSpace, double WordSpace, string Font, IReadOnlyList<(string Name, string Raw)> Settings, string? Space, string? Fill, bool Pattern)
{
    public static DrawState Start { get; } = new(0, 0, "", [], null, null, false);
}

/// <summary>An operator that shows text or draws an object. Start and End are its place in the stream, with its operands.</summary>
internal sealed record DrawOperator(int Start, int End, string Name, IReadOnlyList<TextElement> Text, string Raw, DrawState State, MarkedPart? Mark)
{
    public bool NamedProperties => Mark?.NamedProperties == true;
}

/// <summary>Operators in a marked part share its links to the surrounding parts, even with deep nesting.</summary>
internal sealed class MarkedPart(MarkedPart? outer, string? property, string? layer)
{
    public MarkedPart? Outer { get; } = outer;
    public string? Property { get; } = property;
    public string? Layer { get; } = layer;
    public bool NamedProperties { get; } = property is not null || outer?.NamedProperties == true;
    public int? Id { get; set; }
    public bool Changed { get; set; }
    public bool RepeatedLayer { get; set; }
    public List<(int Start, int End)> Alternatives { get; } = [];
}

/// <summary>
/// Finds the text and image operators in the instructions of a page. Everything else is left exactly as it is, which is
/// why changes are made here: PDFium would write the whole page anew and lose patterns and soft masks.
/// </summary>
internal sealed class ContentStream
{
    private enum Kind { End, Number, Name, String, ArrayStart, ArrayEnd, DictStart, DictEnd, Operator }

    private readonly record struct Token(Kind Kind, int Start, int End, byte[]? Bytes = null, double Number = 0);

    private const int MaxNesting = 512, MaxSettings = 500;

    private readonly byte[] _data;
    private readonly List<(int Start, int End, byte[] New)> _changes = [];
    private bool _unclearMarks;
    private int _at;

    /// <summary>Operators that show at least one character, in order. PDFium makes one text object of each.</summary>
    public List<DrawOperator> Texts { get; } = [];

    /// <summary>Do operators and inline images, in order. PDFium makes one image or form object of each.</summary>
    public List<DrawOperator> Drawings { get; } = [];

    /// <summary>How many q are still open at the end. Negative when there were too many Q.</summary>
    public int OpenStates { get; private set; }

    /// <summary>Only parts that can name a structure element need checking outside the stream.</summary>
    public List<MarkedPart> Marks { get; } = [];

    /// <summary>What the instructions take from the resources of the page: the kind, and the name without its slash.</summary>
    public HashSet<(string Kind, string Name)> Uses { get; } = [];

    private readonly bool _namesOnly;

    /// <param name="namesOnly">Only <see cref="Uses"/> matters, so numbers may be wrong.</param>
    public ContentStream(byte[] data, bool namesOnly = false)
    {
        _data = data;
        _namesOnly = namesOnly;
        Read();
    }

    private void Read()
    {
        var operands = new List<Token>();
        var state = DrawState.Start;
        var saved = new Stack<DrawState>();
        var marked = new Stack<MarkedPart?>();
        MarkedPart? Around() => marked.TryPeek(out var mark) ? mark : null;
        while (true)
        {
            var token = Next();
            if (token.Kind == Kind.End) break;
            if (token.Kind != Kind.Operator)
            {
                operands.Add(token);
                continue;
            }
            var name = Encoding.Latin1.GetString(_data, token.Start, token.End - token.Start);
            var start = operands.Count > 0 ? operands[0].Start : token.Start;
            double Number(int fromEnd) => operands.Count >= fromEnd ? operands[^fromEnd].Number : 0;
            string Raw() => Encoding.Latin1.GetString(_data, start, token.End - start);
            NoteUse(name, operands);
            if (_namesOnly)
            {
                if (name == "BI") SkipInlineImage();
                operands.Clear();
                continue;
            }
            switch (name)
            {
                case "q":
                    if (saved.Count > MaxNesting) throw new InvalidDataException("Too many nested states.");
                    saved.Push(state);
                    OpenStates++;
                    break;
                case "Q":
                    if (saved.TryPop(out var old)) state = old;
                    OpenStates--;
                    if (OpenStates < 0) HasExtraRestore = true;
                    break;
                case "Tc": state = state with { CharSpace = Number(1) }; break;
                case "Tw": state = state with { WordSpace = Number(1) }; break;
                case "Tf": state = state with { Font = operands.Count >= 2 ? Raw() : "" }; break;
                case "gs":
                    var setting = (operands.Count > 0 && operands[^1].Kind == Kind.Name ? NameOf(operands[^1]) : "", Raw());
                    state = state with { Settings = [.. state.Settings.Where(s => s != setting), setting] };
                    if (state.Settings.Count > MaxSettings) throw new InvalidDataException("Too many settings.");
                    break;
                case "g" or "rg" or "k": state = state with { Space = null, Fill = Raw(), Pattern = false }; break;
                case "cs": state = state with { Space = Raw(), Fill = null, Pattern = operands.Count > 0 && operands[^1].Kind == Kind.Name && NameOf(operands[^1]) == "Pattern" }; break;
                case "sc" or "scn": state = state with { Fill = Raw(), Pattern = state.Pattern || operands.Any(o => o.Kind == Kind.Name) }; break;
                case "BDC":
                    var property = operands.Count == 2 && operands[1].Kind == Kind.Name && _data[operands[1].Start] == '/' ? NameOf(operands[1]) : null;
                    var layer = operands.Count > 0 && operands[0].Kind == Kind.Name && NameOf(operands[0]) == "OC" ? Raw() : null;
                    var part = new MarkedPart(Around(), property, layer);
                    ReadProperties(operands, part);
                    if (part.Id is not null || property is not null) Marks.Add(part);
                    marked.Push(part);
                    break;
                case "BMC":
                    if (operands.Count > 0 && operands[0].Kind == Kind.Name && NameOf(operands[0]) == "OC") _unclearMarks = true;
                    marked.Push(Around());
                    break;
                case "EMC": if (!marked.TryPop(out _)) _unclearMarks = true; break;
                case "Tj" or "TJ" or "'" or "\"":
                    if (name == "\"") state = state with { WordSpace = Number(3), CharSpace = Number(2) };
                    var text = operands.Where(o => o.Kind is Kind.String or Kind.Number).ToList();
                    if (name == "\"") text = text.TakeLast(1).ToList();
                    var elements = text.Select(o => new TextElement(o.Bytes, o.Number)).ToArray();
                    if (elements.Any(e => e.Text is { Length: > 0 }))
                        Texts.Add(new DrawOperator(start, token.End, name, elements, "", state, Around()));
                    break;
                case "Do":
                    Drawings.Add(new DrawOperator(start, token.End, name, [], Raw(), state, Around()));
                    break;
                case "BI":
                    var end = SkipInlineImage();
                    Drawings.Add(new DrawOperator(token.Start, end, name, [], Encoding.Latin1.GetString(_data, token.Start, end - token.Start), state, Around()));
                    break;
            }
            operands.Clear();
        }
        if (marked.Count > 0) _unclearMarks = true;
    }

    /// <summary>Tracks the structure ID and the places of inline alternatives. A negative end means we cannot remove it.</summary>
    private void ReadProperties(List<Token> operands, MarkedPart part)
    {
        if (part.Property is not null) return;
        if (operands.Count < 3 || operands[0].Kind != Kind.Name || operands[1].Kind != Kind.DictStart || operands[^1].Kind != Kind.DictEnd)
        {
            part.Id = -1;
            return;
        }
        var i = 2;
        // Keys and values take turns. A value can be a whole array or dictionary.
        while (i + 1 < operands.Count && operands[i].Kind == Kind.Name)
        {
            var (key, value) = (operands[i], operands[i + 1]);
            var depth = 0;
            do
            {
                if (++i >= operands.Count) break;
                if (operands[i].Kind is Kind.DictStart or Kind.ArrayStart) depth++;
                else if (operands[i].Kind is Kind.DictEnd or Kind.ArrayEnd) depth--;
            } while (depth > 0);
            i++;
            switch (NameOf(key))
            {
                case "MCID":
                    part.Id = part.Id is null && value.Kind == Kind.Number &&
                        int.TryParse(_data.AsSpan(value.Start, value.End - value.Start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 0 ? id : -1;
                    break;
                case "ActualText" or "Alt":
                    part.Alternatives.Add((key.Start, value.Kind == Kind.String ? value.End : -1));
                    break;
            }
        }
        if (i != operands.Count - 1) part.Id = -1;
    }

    /// <summary>Stands among the uses for a part that belongs to a layer.</summary>
    public static readonly (string Kind, string Name) LayerUse = ("/OC", "");

    private void NoteUse(string operation, List<Token> operands)
    {
        if (operation == "BDC" && operands.SkipLast(1).Any(o => o.Kind == Kind.Name && NameOf(o) == "OC")) Uses.Add(LayerUse);
        var (kind, fromEnd) = operation switch
        {
            "Do" => ("/XObject", 1), "Tf" => ("/Font", 2), "gs" => ("/ExtGState", 1), "sh" => ("/Shading", 1), "scn" or "SCN" => ("/Pattern", 1),
            "cs" or "CS" => ("/ColorSpace", 1), "BDC" or "DP" => ("/Properties", 1), _ => ("", 0),
        };
        if (fromEnd > 0 && operands.Count >= fromEnd && operands[^fromEnd] is { Kind: Kind.Name } name) Uses.Add((kind, NameOf(name)));
    }

    /// <summary>The bytes of a name, one character for each. A # and two digits stand for one byte.</summary>
    private string NameOf(Token token) => DecodeName(Encoding.Latin1.GetString(_data, token.Start, token.End - token.Start).TrimStart('/'));

    public static string DecodeName(string name) => !name.Contains('#') ? name : System.Text.RegularExpressions.Regex.Replace(name, "#([0-9A-Fa-f]{2})",
        m => ((char)byte.Parse(m.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    public bool HasExtraRestore { get; private set; }

    // Changes

    /// <summary>Writes other text in the place of a text operator.</summary>
    public void Replace(DrawOperator old, IReadOnlyList<TextElement> elements, bool textChanged = true)
    {
        var text = new StringBuilder();
        if (old.Name is "\"") text.Append(CultureInfo.InvariantCulture, $"{N(old.State.WordSpace)} Tw {N(old.State.CharSpace)} Tc ");
        if (old.Name is "\"" or "'") text.Append("T* ");
        var open = false;
        foreach (var element in elements)
        {
            if (element.Font is { } font)
            {
                if (open) text.Append("] TJ ");
                open = false;
                text.Append(font).Append(' ');
                continue;
            }
            if (!open) text.Append('[');
            open = true;
            if (element.Text is { } bytes) text.Append('<').Append(Convert.ToHexString(bytes)).Append('>');
            else text.Append(N(element.Move)).Append(' ');
        }
        if (open) text.Append("] TJ");
        _changes.Add((old.Start, old.End, Encoding.Latin1.GetBytes(text.ToString())));
        if (!textChanged) return;
        // The second copy of the text no longer says what is on the page. The rest of the properties stays.
        for (var mark = old.Mark; mark is not null && !mark.Changed; mark = mark.Outer)
        {
            mark.Changed = true;
            if (mark.Id < 0) throw new InvalidDataException("Unclear marked content number.");
            foreach (var (start, end) in mark.Alternatives)
            {
                if (end < 0) throw new InvalidDataException("A replacement text cannot be taken out.");
                _changes.Add((start, end, []));
            }
        }
    }

    /// <summary>Leaves out everything from a place on.</summary>
    public void Cut(int from) => _changes.Add((from, _data.Length, []));

    public void Remove(DrawOperator old) => _changes.Add((old.Start, old.End, []));

    /// <summary>Takes a drawing out and draws it at the end instead, on top of the rest and free of any clipping.</summary>
    /// <param name="plain">The graphics settings that set no soft mask.</param>
    public void MoveToEnd(DrawOperator old, Affine matrix, IReadOnlySet<string> plain)
    {
        if (HasExtraRestore || _unclearMarks) throw new InvalidDataException("The states of the page do not match.");
        // A pattern or a soft mask stays where it is on the page, so the drawing would look different elsewhere.
        if (old.State.Pattern || old.State.Settings.Any(s => !plain.Contains(s.Name))) throw new InvalidDataException("The state of a drawing cannot be repeated.");
        // Layer membership follows BDC/EMC, independently of the graphics stack. Never duplicate an MCID.
        var layers = new Stack<string>();
        for (var mark = old.Mark; mark is not null; mark = mark.Outer)
            if (mark.Layer is { } layer)
            {
                if (mark.Property is null || layers.Count >= MaxNesting) throw new InvalidDataException("A layer cannot be repeated.");
                mark.RepeatedLayer = true;
                layers.Push(layer);
            }
        Remove(old);
        var close = new StringBuilder("\n").Insert(1, "Q ", Math.Max(0, OpenStates) + 1).Append('\n');
        var settings = string.Join(' ', old.State.Settings.Select(s => s.Raw).Append(old.State.Space).Append(old.State.Fill).Where(s => s is not null));
        _changes.Add((0, 0, "q\n"u8.ToArray()));
        var drawing = new StringBuilder().Append(close).Append("q ").Append(settings)
            .Append($" {N(matrix.A)} {N(matrix.B)} {N(matrix.C)} {N(matrix.D)} {N(matrix.E)} {N(matrix.F)} cm ");
        foreach (var layer in layers) drawing.Append(layer).Append(' ');
        drawing.Append(old.Raw).Append(' ');
        foreach (var _ in layers) drawing.Append("EMC ");
        drawing.Append("Q\n");
        _changes.Add((_data.Length, _data.Length, Encoding.Latin1.GetBytes(drawing.ToString())));
    }

    /// <summary>
    /// The changed instructions, cut at the same places as before. A page can have several streams, and later changes by
    /// PDFium write a whole stream anew, so what this program added has to stay in a stream of its own.
    /// </summary>
    /// <param name="ends">Where each old stream ends.</param>
    public List<byte[]> ToParts(IReadOnlyList<int> ends)
    {
        var parts = new List<byte[]>();
        using var output = new MemoryStream(_data.Length + 1024);
        var at = 0;
        var next = 0;
        void Copy(int until)
        {
            while (next < ends.Count && ends[next] <= until)
            {
                if (ends[next] > at)
                {
                    output.Write(_data, at, ends[next] - at);
                    at = ends[next];
                }
                next++;
                parts.Add(output.ToArray());
                output.SetLength(0);
            }
            if (until > at) output.Write(_data, at, until - at);
            at = Math.Max(at, until);
        }
        foreach (var (start, end, bytes) in _changes.OrderBy(c => c.Start).ThenBy(c => c.End))
        {
            if (start < at) throw new InvalidDataException("Changes overlap.");
            Copy(start);
            // Spaces keep the neighbours apart.
            output.WriteByte((byte)' ');
            output.Write(bytes);
            output.WriteByte((byte)' ');
            at = end;
        }
        Copy(_data.Length);
        if (output.Length > 0) parts.Add(output.ToArray());
        return parts;
    }

    private static string N(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

    // Reading tokens

    private static bool IsSpace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    private Token Next()
    {
        while (_at < _data.Length)
        {
            if (IsSpace(_data[_at])) _at++;
            else if (_data[_at] == '%') while (_at < _data.Length && _data[_at] is not (10 or 13)) _at++;
            else break;
        }
        if (_at >= _data.Length) return new Token(Kind.End, _at, _at);
        var start = _at;
        var first = _data[_at];
        switch (first)
        {
            case (byte)'(': return new Token(Kind.String, start, _at, ReadString()) with { End = _at };
            case (byte)'[': _at++; return new Token(Kind.ArrayStart, start, _at);
            case (byte)']': _at++; return new Token(Kind.ArrayEnd, start, _at);
            case (byte)'<' when _at + 1 < _data.Length && _data[_at + 1] == '<': _at += 2; return new Token(Kind.DictStart, start, _at);
            case (byte)'>' when _at + 1 < _data.Length && _data[_at + 1] == '>': _at += 2; return new Token(Kind.DictEnd, start, _at);
            case (byte)'<': return new Token(Kind.String, start, _at, ReadHex()) with { End = _at };
            case (byte)'/':
                _at++;
                SkipWord();
                return new Token(Kind.Name, start, _at);
            case (byte)')' or (byte)'>' or (byte)'{' or (byte)'}':
                _at++;
                return new Token(Kind.Name, start, _at);
        }
        SkipWord();
        var word = _data.AsSpan(start, _at - start);
        return first is (byte)'+' or (byte)'-' or (byte)'.' or (>= (byte)'0' and <= (byte)'9')
            ? new Token(Kind.Number, start, _at, Number: ReadNumber(word))
            : new Token(word.SequenceEqual("true"u8) || word.SequenceEqual("false"u8) || word.SequenceEqual("null"u8) ? Kind.Name : Kind.Operator, start, _at);
    }

    private void SkipWord()
    {
        while (_at < _data.Length && !IsSpace(_data[_at]) && !IsDelimiter(_data[_at])) _at++;
    }

    private double ReadNumber(ReadOnlySpan<byte> word) =>
        double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : _namesOnly ? 0 : throw new InvalidDataException("A number cannot be read.");

    private byte[] ReadString()
    {
        var bytes = new List<byte>();
        var depth = 0;
        while (_at < _data.Length)
        {
            var b = _data[_at++];
            if (b == '(' && depth++ == 0) continue;
            if (b == ')' && --depth == 0) return [.. bytes];
            if (b == 13)
            {
                if (_at < _data.Length && _data[_at] == 10) _at++;
                b = 10;
            }
            if (b != '\\')
            {
                bytes.Add(b);
                continue;
            }
            if (_at >= _data.Length) break;
            b = _data[_at++];
            switch (b)
            {
                case (byte)'n': bytes.Add(10); break;
                case (byte)'r': bytes.Add(13); break;
                case (byte)'t': bytes.Add(9); break;
                case (byte)'b': bytes.Add(8); break;
                case (byte)'f': bytes.Add(12); break;
                case 10: break;
                case 13: if (_at < _data.Length && _data[_at] == 10) _at++; break;
                case >= (byte)'0' and <= (byte)'7':
                    var value = b - '0';
                    for (var i = 0; i < 2 && _at < _data.Length && _data[_at] is >= (byte)'0' and <= (byte)'7'; i++) value = value * 8 + _data[_at++] - '0';
                    bytes.Add((byte)value);
                    break;
                default: bytes.Add(b); break;
            }
        }
        throw new InvalidDataException("A text has no end.");
    }

    private byte[] ReadHex()
    {
        var digits = new StringBuilder();
        for (_at++; _at < _data.Length; _at++)
        {
            var b = _data[_at];
            if (b == '>')
            {
                _at++;
                if (digits.Length % 2 == 1) digits.Append('0');
                return Convert.FromHexString(digits.ToString());
            }
            if (Uri.IsHexDigit((char)b)) digits.Append((char)b);
        }
        throw new InvalidDataException("A text has no end.");
    }

    /// <summary>The bytes of an inline image are not instructions, so its end has to be searched for.</summary>
    private int SkipInlineImage()
    {
        while (true)
        {
            var token = Next();
            if (token.Kind == Kind.End) throw new InvalidDataException("An image has no end.");
            // An abbreviation such as /G is noted too, which does no harm.
            if (token.Kind == Kind.Name) Uses.Add(("/ColorSpace", NameOf(token)));
            if (token.Kind == Kind.Operator && _data.AsSpan(token.Start, token.End - token.Start).SequenceEqual("ID"u8)) break;
        }
        for (var i = _at + 1; i + 1 < _data.Length; i++)
        {
            if (_data[i] != 'E' || _data[i + 1] != 'I' || !IsSpace(_data[i - 1]) || i + 2 < _data.Length && !IsSpace(_data[i + 2]) && !IsDelimiter(_data[i + 2])) continue;
            var after = _data.AsSpan(i + 2, Math.Min(16, _data.Length - i - 2));
            if (after.IndexOfAnyExceptInRange((byte)9, (byte)126) >= 0) continue;
            return _at = i + 2;
        }
        throw new InvalidDataException("An image has no end.");
    }
}

/// <summary>A matrix as PDF writes it: x' = Ax + Cy + E, y' = Bx + Dy + F.</summary>
internal readonly record struct Affine(double A, double B, double C, double D, double E, double F)
{
    public (double X, double Y) Map(double x, double y) => (A * x + C * y + E, B * x + D * y + F);

    /// <summary>First this one, then <paramref name="next"/>.</summary>
    public Affine Then(Affine next) => new(
        A * next.A + B * next.C, A * next.B + B * next.D, C * next.A + D * next.C, C * next.B + D * next.D,
        E * next.A + F * next.C + next.E, E * next.B + F * next.D + next.F);
}
