using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FastPdf.Engine;

/// <summary>
/// Takes data out of a file that does not show on a page but travels with it: what the program that made it keeps for
/// itself, descriptions of pictures, attached files, small previews and actions. A page can also list pictures and
/// texts of other pages among its resources, so what a page does not use goes too.
/// </summary>
internal sealed class HiddenData
{
    /// <param name="UnclearPages">Pages with contents that cannot be read well enough to tell what they use. Count from 0.</param>
    public readonly record struct Result(bool Changed, IReadOnlyList<int> UnclearPages);

    private const int ObjectsPerCall = 400;

    /// <summary>Instructions of a page that are longer than this are not read, so the page becomes a picture.</summary>
    private const int LongestInstructions = 48 << 20;

    /// <summary>Many pages can share one very long stream, and each look at it takes time.</summary>
    private const int MostTooLong = 50;

    private static readonly HashSet<string> Everywhere = ["/Metadata", "/PieceInfo", "/AF", "/Alternates", "/OPI", "/Ref", "/LastModified"];

    /// <summary>All that a page needs to look the way it does.</summary>
    private static readonly HashSet<string> OfPages = ["/Type", "/Parent", "/MediaBox", "/CropBox", "/BleedBox", "/TrimBox", "/ArtBox", "/Rotate", "/UserUnit", "/Group", "/Resources", "/Contents"];

    private static readonly string[] Kinds = ["/Font", "/XObject", "/ExtGState", "/ColorSpace", "/Pattern", "/Shading", "/Properties"];

    /// <summary>Something with instructions: a page, a form, a pattern, or a font that is drawn.</summary>
    /// <param name="Dict">Where its resources are.</param>
    /// <param name="Uses">Null when the instructions cannot be read.</param>
    private sealed record Drawn(string Key, JsonObject Dict, string[] Streams)
    {
        public HashSet<(string Kind, string Name)>? Uses { get; set; }
    }

    private int _tooLong;
    private readonly Qpdf _qpdf;
    private readonly string _file;
    private readonly string _temp;
    private readonly JsonObject _objects;
    private readonly JsonNode _header;
    private readonly HashSet<string> _changed = [];
    private readonly Dictionary<string, Drawn> _drawn = [];
    private readonly HashSet<string> _unclear = [];

    /// <summary>
    /// Objects that are resources ("/Resources") or a list whose names belong to the file (the kind of the list). In such
    /// a list a name does not mean what it means elsewhere.
    /// </summary>
    private readonly Dictionary<string, string> _lists = [];

    private HiddenData(Qpdf qpdf, string file, string temp, string json)
    {
        (_qpdf, _file, _temp) = (qpdf, file, temp);
        var parts = JsonNode.Parse(json)!["qpdf"]!.AsArray();
        _header = parts[0]!;
        _objects = parts[1]!.AsObject();
    }

    /// <summary>Writes the output only when there is something to take out and every page is clear.</summary>
    public static async Task<Result> RemoveAsync(Qpdf qpdf, string input, string output, CancellationToken ct)
    {
        try
        {
            var data = await FindAsync(qpdf, input, output, ct).ConfigureAwait(false);
            var unclear = data.UnclearPages();
            if (unclear.Count > 0 || data._changed.Count == 0) return new Result(false, unclear);
            var file = $"{output}.json";
            await File.WriteAllBytesAsync(file, data.MakeUpdate(), ct).ConfigureAwait(false);
            await qpdf.RunAsync([input, $"--update-from-json={file}", output], null, ct).ConfigureAwait(false);
            return new Result(true, []);
        }
        finally
        {
            RemoveTemporary(output);
        }
    }

    /// <summary>Whether <see cref="RemoveAsync"/> would find nothing in this file.</summary>
    /// <param name="temp">Start of the names of temporary files.</param>
    public static async Task<bool> IsCleanAsync(Qpdf qpdf, string file, string temp, CancellationToken ct)
    {
        try
        {
            var data = await FindAsync(qpdf, file, temp, ct).ConfigureAwait(false);
            return data._changed.Count == 0 && data._unclear.Count == 0;
        }
        finally
        {
            RemoveTemporary(temp);
        }
    }

    private static void RemoveTemporary(string start)
    {
        // The usual way of matching would also take the file whose name is the start itself.
        var exact = new EnumerationOptions { MatchType = MatchType.Simple };
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(start)!, Path.GetFileName(start) + ".*", exact)) Delete(file);
    }

    /// <summary>A virus scanner can hold a new file for a moment. What still stays is removed when the program starts again.</summary>
    private static void Delete(string file)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                File.Delete(file);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(20 * attempt); }
        }
    }

    /// <summary>The list of all objects has no contents, but large documents have very many objects.</summary>
    private const int MostObjects = 300 << 20;

    private static async Task<HiddenData> FindAsync(Qpdf qpdf, string file, string temp, CancellationToken ct)
    {
        var data = new HiddenData(qpdf, file, temp, await qpdf.RunAsync(["--json=2", "--json-key=qpdf", "--json-stream-data=none", file], null, ct, MostObjects).ConfigureAwait(false));
        foreach (var (_, dict, _) in data.Dictionaries()) data.FindLists(dict, null);
        foreach (var (key, value) in data._objects)
            if (key != "trailer" && data.Drop(value is JsonObject item ? item["stream"]?["dict"] ?? item["value"] : null, data._lists.GetValueOrDefault(key), key)) data._changed.Add(key);
        // What a layer hides would show in the new file, which has no layers.
        foreach (var (key, dict, isStream) in data.Dictionaries())
            if (isStream && dict.ContainsKey("/OC")) data._unclear.Add(key);
        await data.ReadInstructionsAsync(ct).ConfigureAwait(false);
        foreach (var drawn in data._drawn.Values) data.DropUnused(drawn);
        await data.CleanPhotosAsync(ct).ConfigureAwait(false);
        return data;
    }

    // Entries that never show

    private static bool HasResources(JsonObject dict, string? subtype) =>
        TextOf(dict["/Type"]) is "/Page" or "/Pages" || dict.ContainsKey("/PatternType") || subtype is "/Form" or "/Type3";

    /// <summary>What an entry holds, when its name says so where it is: resources, a list, or anything else.</summary>
    private string? ListUnder(JsonObject entries, string? list, string name)
    {
        if (list == "/Resources") return Kinds.Contains(name) ? name : null;
        if (list is not null) return null;
        var subtype = TextOf(Follow(entries["/Subtype"]));
        return name switch
        {
            "/Resources" when HasResources(entries, subtype) => name,
            "/CharProcs" when subtype == "/Type3" => name,
            "/Colorants" => name,
            _ => null,
        };
    }

    /// <summary>Notes the resources and lists that are objects of their own.</summary>
    private void FindLists(JsonNode? value, string? list)
    {
        if (value is JsonArray array)
        {
            foreach (var item in array) FindLists(item, null);
        }
        else if (value is JsonObject entries)
        {
            foreach (var (name, item) in entries)
            {
                var under = ListUnder(entries, list, name);
                var target = item;
                for (var i = 0; under is not null && i < 10 && TextOf(target) is { } text && IsReference(text); i++)
                {
                    if (!_lists.TryAdd($"obj:{text}", under)) break;
                    var found = _objects[$"obj:{text}"];
                    target = found?["stream"]?["dict"] ?? found?["value"];
                }
                FindLists(target, under);
            }
        }
    }

    private bool Drop(JsonNode? value, string? list, string owner)
    {
        var dropped = false;
        if (value is JsonArray array)
        {
            foreach (var item in array) dropped |= Drop(item, null, owner);
            return dropped;
        }
        if (value is not JsonObject entries) return false;
        var isList = list is not null && list != "/Resources";
        var page = list is null && TextOf(entries["/Type"]) == "/Page";
        foreach (var (name, item) in entries.ToArray())
        {
            if (!isList && Everywhere.Contains(name) || page && !OfPages.Contains(name)) dropped |= entries.Remove(name);
            else
            {
                // Lists of resources are looked at where their unused entries go. Nothing else takes from these two.
                if (list is "/CharProcs" or "/Colorants" && Everywhere.Contains(name) && !Fits(list, item)) _unclear.Add(owner);
                dropped |= Drop(item, ListUnder(entries, list, name), owner);
            }
        }
        return dropped;
    }

    /// <summary>Whether this is what such a list holds, and not the data that its name stands for elsewhere.</summary>
    private bool Fits(string list, JsonNode? item)
    {
        var target = Follow(item);
        var entries = target as JsonObject;
        if (entries is not null && TextOf(Follow(entries["/Type"])) is "/Metadata" or "/Filespec" or "/EmbeddedFile") return false;
        var stream = TextOf(item) is { } text && IsReference(text) && _objects[$"obj:{text}"]?["stream"] is not null;
        return list switch
        {
            "/XObject" => stream && TextOf(Follow(entries?["/Subtype"])) is "/Form" or "/Image" or "/PS",
            "/CharProcs" => stream,
            "/Colorants" => target is JsonArray { Count: > 0 } color && TextOf(color[0]) == "/Separation",
            "/ColorSpace" => target is JsonArray || TextOf(target) is ['/', ..],
            _ => entries is not null,
        };
    }

    // Resources that are not used

    private static string? TextOf(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsReference(string? text) => text is not null && text.EndsWith(" R", StringComparison.Ordinal) && char.IsAsciiDigit(text[0]);

    /// <summary>What a reference points to: the value, or the dictionary of a stream.</summary>
    private JsonNode? Follow(JsonNode? node)
    {
        for (var i = 0; i < 10; i++)
        {
            if (TextOf(node) is not { } text || !IsReference(text)) return node;
            var target = _objects[$"obj:{text}"];
            node = target?["stream"]?["dict"] ?? target?["value"];
        }
        return null;
    }

    private IEnumerable<(string Key, JsonObject Dict, bool IsStream)> Dictionaries()
    {
        foreach (var (key, item) in _objects)
        {
            if (item?["stream"]?["dict"] is JsonObject dict) yield return (key, dict, true);
            else if (item?["value"] is JsonObject value) yield return (key, value, false);
        }
    }

    private async Task ReadInstructionsAsync(CancellationToken ct)
    {
        foreach (var (key, dict, isStream) in Dictionaries())
        {
            string[]? streams = null;
            if (isStream)
            {
                if (TextOf(Follow(dict["/Subtype"])) == "/Form" || dict.ContainsKey("/PatternType")) streams = [key];
            }
            else if (TextOf(dict["/Type"]) == "/Page")
            {
                var contents = TextOf(dict["/Contents"]) is { } one && Follow(dict["/Contents"]) is not JsonArray ? [one] : Follow(dict["/Contents"]) is JsonArray many ? many.Select(TextOf).ToArray() : [];
                streams = [.. contents.Where(IsReference).Select(c => $"obj:{c}")];
            }
            else if (TextOf(Follow(dict["/Subtype"])) == "/Type3")
                streams = Follow(dict["/CharProcs"]) is JsonObject glyphs ? [.. glyphs.Select(g => TextOf(g.Value)).Where(IsReference).Select(g => $"obj:{g}").Distinct()] : [];
            if (streams is not null) _drawn[key] = new Drawn(key, dict, streams);
        }
        var waiting = new List<Drawn>();
        foreach (var drawn in _drawn.Values)
        {
            waiting.Add(drawn);
            if (waiting.Sum(d => d.Streams.Length) < ObjectsPerCall) continue;
            await ReadUsesAsync(waiting, ct).ConfigureAwait(false);
            waiting.Clear();
        }
        if (waiting.Count > 0) await ReadUsesAsync(waiting, ct).ConfigureAwait(false);
    }

    private async Task ReadUsesAsync(IReadOnlyList<Drawn> some, CancellationToken ct)
    {
        if (_tooLong > MostTooLong) return;
        string[] keys = [.. some.SelectMany(d => d.Streams).Distinct()];
        string? json;
        try { json = await ReadObjectsAsync(keys, ["--json-stream-data=inline"], ct, LongestInstructions).ConfigureAwait(false); }
        catch (PageToolException e) when (e.Error == PageToolError.TooMuch)
        {
            _tooLong++;
            if (some.Count == 1 || keys.Length == 1) return;
            var half = some.Count / 2;
            await ReadUsesAsync([.. some.Take(half)], ct).ConfigureAwait(false);
            await ReadUsesAsync([.. some.Skip(half)], ct).ConfigureAwait(false);
            return;
        }
        using var document = json is null ? null : JsonDocument.Parse(json);
        foreach (var drawn in some)
        {
            using var data = new MemoryStream();
            var readable = true;
            foreach (var key in drawn.Streams)
            {
                // What is left of the filters is what qpdf could not decode.
                if (document!.RootElement.GetProperty("qpdf")[1].TryGetProperty(key, out var item) && item.TryGetProperty("stream", out var stream) && !stream.GetProperty("dict").TryGetProperty("/Filter", out _))
                {
                    data.Write(stream.GetProperty("data").GetBytesFromBase64());
                    data.WriteByte((byte)'\n');
                }
                else readable = false;
            }
            if (!readable) continue;
            try { drawn.Uses = new ContentStream(data.ToArray(), namesOnly: true).Uses; }
            catch (InvalidDataException) { }
        }
    }

    private async Task<string?> ReadObjectsAsync(string[] keys, string[] options, CancellationToken ct, int most = int.MaxValue)
    {
        if (keys.Length == 0) return null;
        var objects = keys.Select(k => $"--json-object={k["obj:".Length..].Replace(" R", "").Replace(' ', ',')}");
        return await _qpdf.RunAsync(["--json=2", "--json-key=qpdf", "--decode-level=generalized", .. options, .. objects, _file],
            null, ct, Math.Min(most, 150 << 20)).ConfigureAwait(false);
    }

    /// <summary>The bytes of a name, one character for each, like <see cref="ContentStream.Uses"/> has them.</summary>
    internal static string NameOf(string key) => key.StartsWith("n:/", StringComparison.Ordinal)
        ? ContentStream.DecodeName(key[3..])
        : Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(key[1..]));

    private void DropUnused(Drawn drawn)
    {
        if (Follow(drawn.Dict["/Resources"]) is not JsonObject resources)
        {
            // Forms take what they need from the page, which is looked at there. PDFium gives every page resources of its own.
            if (drawn.Uses is null || drawn.Uses.Contains(ContentStream.LayerUse) || HasInherited(drawn.Dict)) _unclear.Add(drawn.Key);
            return;
        }
        if (AllUses(drawn, resources) is not { } uses)
        {
            _unclear.Add(drawn.Key);
            return;
        }
        if (uses.Contains(ContentStream.LayerUse) || Follow(resources["/Properties"]) is JsonObject properties && properties.Any(p => uses.Contains(("/Properties", NameOf(p.Key))) && IsLayer(p.Value)))
        {
            _unclear.Add(drawn.Key);
            return;
        }
        // A copy, because others may share the old one and use other parts of it.
        var kept = new JsonObject();
        var dropped = false;
        foreach (var (kind, value) in resources)
        {
            if (!Kinds.Contains(kind))
            {
                // Old files name the kinds of operators here. Anything else is not known to be harmless.
                if (kind == "/ProcSet") kept[kind] = value?.DeepClone();
                else dropped = true;
                continue;
            }
            var entries = new JsonObject();
            if (Follow(value) is JsonObject old)
                foreach (var (name, item) in old)
                {
                    if (uses.Contains((kind, NameOf(name))) || kind == "/ColorSpace" && NameOf(name).StartsWith("Default", StringComparison.Ordinal))
                    {
                        if (Everywhere.Contains(name) && !Fits(kind, item)) _unclear.Add(drawn.Key);
                        entries[name] = item?.DeepClone();
                    }
                    else dropped = true;
                }
            if (entries.Count > 0) kept[kind] = entries;
        }
        if (!dropped) return;
        drawn.Dict["/Resources"] = kept;
        _changed.Add(drawn.Key);
    }

    private bool HasInherited(JsonObject dict)
    {
        var above = TextOf(dict["/Type"]) == "/Page" ? Follow(dict["/Parent"]) as JsonObject : null;
        for (var i = 0; above is not null && i < 100; i++)
        {
            if (above.ContainsKey("/Resources")) return true;
            above = Follow(above["/Parent"]) as JsonObject;
        }
        return above is not null;
    }

    private bool IsLayer(JsonNode? value) => Follow(value) is JsonObject entries && (TextOf(Follow(entries["/Type"])) is "/OCG" or "/OCMD" || entries.ContainsKey("/OCGs"));

    /// <summary>Forms without resources of their own take them from the page, so what they use counts as well.</summary>
    private HashSet<(string Kind, string Name)>? AllUses(Drawn drawn, JsonObject resources)
    {
        if (drawn.Uses is null) return null;
        var uses = new HashSet<(string Kind, string Name)>(drawn.Uses);
        var next = new Queue<(string Kind, string Name)>(uses);
        while (next.TryDequeue(out var use))
        {
            if (use.Kind is not ("/XObject" or "/Pattern" or "/Font") || Follow(resources[use.Kind]) is not JsonObject entries) continue;
            foreach (var (name, item) in entries)
            {
                if (NameOf(name) != use.Name || TextOf(item) is not { } text || !_drawn.TryGetValue($"obj:{text}", out var inner) || inner.Dict.ContainsKey("/Resources")) continue;
                if (inner.Uses is null) return null;
                foreach (var more in inner.Uses) if (uses.Add(more)) next.Enqueue(more);
            }
        }
        return uses;
    }

    // Photos

    private async Task CleanPhotosAsync(CancellationToken ct)
    {
        var photos = Dictionaries().Where(d => d.IsStream && FilterOf(d.Dict) is "/DCTDecode" or "/JPXDecode").Select(d => d.Key).ToArray();
        foreach (var some in photos.Chunk(ObjectsPerCall))
        {
            var prefix = $"{_temp}.data";
            var json = JsonNode.Parse((await ReadObjectsAsync(some, ["--json-stream-data=file", $"--json-stream-prefix={prefix}"], ct).ConfigureAwait(false))!)!["qpdf"]![1]!;
            foreach (var key in some)
            {
                var stream = json[key]?["stream"];
                if (TextOf(stream?["datafile"]) is not { } path || stream!["dict"] is not JsonObject dict)
                {
                    _unclear.Add(key);
                    continue;
                }
                // qpdf gives such a stream as it is, with every filter still on it.
                var filters = Follow(dict["/Filter"]) is JsonArray several ? several.Select(f => TextOf(Follow(f))).ToArray() : [TextOf(Follow(dict["/Filter"]))];
                var data = PhotoData.Unwrap(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false), filters.AsSpan(..^1), Follow(dict["/DecodeParms"]) is null);
                var filter = filters[^1];
                if ((data is null ? null : filter == "/DCTDecode" ? PhotoData.CleanJpeg(data) : filter == "/JPXDecode" ? PhotoData.CleanJpeg2000(data) : null) is not { } clean) _unclear.Add(key);
                else if (clean.Length != data!.Length)
                {
                    await File.WriteAllBytesAsync(path, clean, ct).ConfigureAwait(false);
                    Drop(dict, null, key);
                    dict.Remove("/Length");
                    if (filters.Length > 1) dict["/Filter"] = filter;
                    _objects[key] = new JsonObject { ["stream"] = new JsonObject { ["datafile"] = path, ["dict"] = dict.DeepClone() } };
                    _changed.Add(key);
                    continue;
                }
                Delete(path);
            }
        }
    }

    private string? FilterOf(JsonObject dict) => Follow(dict["/Filter"]) switch
    {
        JsonArray { Count: > 0 } many => TextOf(Follow(many[^1])),
        var one => TextOf(one),
    };

    // The result

    /// <summary>Pages that lead to something unclear.</summary>
    private List<int> UnclearPages()
    {
        if (_unclear.Count == 0) return [];
        var pages = new List<string>();
        var seen = new HashSet<string>();
        void Walk(string? reference)
        {
            if (!IsReference(reference) || !seen.Add(reference!)) return;
            if (Follow(JsonValue.Create(reference)) is not JsonObject node) return;
            if (Follow(node["/Kids"]) is JsonArray kids) foreach (var kid in kids) Walk(TextOf(kid));
            else pages.Add($"obj:{reference}");
        }
        Walk(TextOf((Follow(_objects["trailer"]?["value"]?["/Root"]) as JsonObject)?["/Pages"]));
        return [.. Enumerable.Range(0, pages.Count).Where(i => LeadsToUnclear(pages[i]))];
    }

    private bool LeadsToUnclear(string page)
    {
        var seen = new HashSet<string> { page };
        var next = new Stack<string>(seen);
        while (next.TryPop(out var key))
        {
            if (_unclear.Contains(key)) return true;
            Visit(_objects[key]);
        }
        return false;

        void Visit(JsonNode? node)
        {
            if (node is JsonArray array) foreach (var item in array) Visit(item);
            else if (node is JsonObject entries)
            {
                foreach (var (name, item) in entries) if (name != "/Parent") Visit(item);
            }
            else if (TextOf(node) is { } text && IsReference(text) && seen.Add($"obj:{text}")) next.Push($"obj:{text}");
        }
    }

    private byte[] MakeUpdate()
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("qpdf");
            _header.WriteTo(writer);
            writer.WriteStartObject();
            foreach (var key in _changed)
            {
                writer.WritePropertyName(key);
                _objects[key]!.WriteTo(writer);
            }
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return output.ToArray();
    }
}
