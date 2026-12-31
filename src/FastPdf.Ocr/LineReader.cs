using System.Text;
using Microsoft.ML.OnnxRuntime;

namespace FastPdf.Ocr;

/// <summary>
/// One character as it was read. Center goes from 0 to 1 along the line. Traditional is the best guess for the
/// traditional form when the character is a simplified one.
/// </summary>
internal readonly record struct ReadChar(string Text, double Center, float Sure, string? Traditional);

internal sealed record ReadBox(Box Box, IReadOnlyList<ReadChar> Chars)
{
    public double Sure { get; } = Chars.Count == 0 ? 0 : Chars.Average(c => c.Sure);
}

/// <summary>Reads the text in boxes that hold one line each.</summary>
internal sealed class LineReader
{
    private const int LineHeight = 48, LeastWidth = 320, MostWidth = 4800, Together = 6, WidthTogether = 4800;

    private readonly InferenceSession _session;

    /// <summary>What each class of the network stands for. The first one is no character.</summary>
    private readonly string[] _characters;

    /// <summary>For each class that is a simplified character: the classes of its traditional forms.</summary>
    private readonly Dictionary<int, int[]> _traditional;
    private readonly HashSet<string> _onlyTraditional;

    public LineReader(InferenceSession session)
    {
        _session = session;
        _characters = ["", .. session.ModelMetadata.CustomMetadataMap["character"].Split('\n').Select(c => c.TrimEnd('\r')), " "];
        (_traditional, _onlyTraditional) = Forms(_characters);
    }

    /// <summary>Reads the list of simplified characters into the classes of the network. The first class is no character.</summary>
    internal static (Dictionary<int, int[]> Traditional, HashSet<string> OnlyTraditional) Forms(string[] characters)
    {
        var (traditional, onlyTraditional) = (new Dictionary<int, int[]>(), new HashSet<string>());
        var classes = new Dictionary<string, int>();
        for (var i = 1; i < characters.Length; i++) classes.TryAdd(characters[i], i);
        using var list = new StreamReader(typeof(LineReader).Assembly.GetManifestResourceStream("simplified.txt")!, Encoding.UTF8);
        while (list.ReadLine() is { } line)
        {
            var forms = line[1..].Select(c => classes.GetValueOrDefault(c.ToString())).Where(c => c > 0).ToArray();
            if (forms.Length > 0 && classes.TryGetValue(line[..1], out var simplified)) traditional[simplified] = forms;
            onlyTraditional.UnionWith(forms.Select(c => characters[c]));
        }
        onlyTraditional.ExceptWith(traditional.Keys.Select(c => characters[c]));
        return (traditional, onlyTraditional);
    }

    public ReadBox[] Read(ColorPicture picture, IReadOnlyList<Box> boxes, CancellationToken ct)
    {
        var results = new ReadBox[boxes.Count];
        // Lines of a similar length go together, because all of them are filled up to the longest. Long lines need much memory.
        var group = new List<int>();
        foreach (var i in Enumerable.Range(0, boxes.Count).OrderBy(i => boxes[i].Width / boxes[i].Height))
        {
            if (group.Count == Together || group.Count > 0 && (group.Count + 1) * LineHeight * boxes[i].Width / boxes[i].Height > WidthTogether) End();
            group.Add(i);
        }
        if (group.Count > 0) End();
        return results;

        void End()
        {
            ct.ThrowIfCancellationRequested();
            ReadGroup(picture, boxes, group, results);
            group.Clear();
        }
    }

    private void ReadGroup(ColorPicture picture, IReadOnlyList<Box> boxes, List<int> group, ReadBox[] results)
    {
        var widths = group.Select(i => (int)Math.Clamp(Math.Ceiling(LineHeight * boxes[i].Width / boxes[i].Height), 8, MostWidth)).ToArray();
        var width = Math.Max(LeastWidth, widths.Max());
        var plane = LineHeight * width;
        var data = new float[group.Count * 3 * plane];
        Parallel.For(0, group.Count * LineHeight, row =>
        {
            var (line, y) = Math.DivRem(row, LineHeight);
            var box = boxes[group[line]];
            var (sin, cos) = Math.SinCos(box.Angle);
            var step = box.Height / LineHeight;
            var stepAlong = box.Width / widths[line];
            var perSide = Math.Clamp((int)Math.Ceiling(step), 1, 6);
            for (var x = 0; x < widths[line]; x++)
            {
                var (px, py) = box.At((x + 0.5) * stepAlong - box.Width / 2, (y + 0.5) * step - box.Height / 2);
                var (b, g, r) = picture.Sample(px, py, step * cos, step * sin, perSide);
                var at = line * 3 * plane + y * width + x;
                data[at] = b;
                data[at + plane] = g;
                data[at + 2 * plane] = r;
            }
        });
        using var input = OrtValue.CreateTensorValueFromMemory(data, [group.Count, 3, LineHeight, width]);
        using var options = new RunOptions();
        using var output = _session.Run(options, _session.InputNames, [input], _session.OutputNames);
        var shape = output[0].GetTensorTypeAndShape().Shape;
        var (steps, classes) = ((int)shape[1], (int)shape[2]);
        var scores = output[0].GetTensorDataAsSpan<float>();
        for (var i = 0; i < group.Count; i++)
            results[group[i]] = new ReadBox(boxes[group[i]], Decode(scores.Slice(i * steps * classes, steps * classes), steps, classes, (double)width / widths[i]));
    }

    /// <summary>The network says for every narrow strip of the line what is there. The same answer in a row is one character.</summary>
    private List<ReadChar> Decode(ReadOnlySpan<float> scores, int steps, int classes, double filled)
    {
        var chars = new List<ReadChar>();
        var last = 0;
        var (first, best, bestStep) = (0, 0f, 0);
        for (var step = 0; step <= steps; step++)
        {
            var now = 0;
            var score = 0f;
            if (step < steps)
            {
                var strip = scores.Slice(step * classes, classes);
                now = System.Numerics.Tensors.TensorPrimitives.IndexOfMax(strip);
                score = strip[now];
            }
            if (now != last)
            {
                if (last != 0) Add(scores.Slice(bestStep * classes, classes), last, (first + step) / 2.0);
                (first, best, bestStep) = (step, 0f, step);
            }
            if (score > best) (best, bestStep) = (score, step);
            last = now;
        }
        return chars;

        void Add(ReadOnlySpan<float> strip, int character, double middle)
        {
            if (character >= _characters.Length) return;
            string? traditional = null;
            if (_traditional.TryGetValue(character, out var forms))
            {
                var form = forms[0];
                foreach (var other in forms)
                    if (strip[other] > strip[form]) form = other;
                traditional = _characters[form];
            }
            chars.Add(new ReadChar(_characters[character], Math.Clamp(middle / steps * filled, 0, 1), strip[character], traditional));
        }
    }

    /// <summary>A character that only traditional text has.</summary>
    public bool IsTraditional(string character) => _onlyTraditional.Contains(character);
}
