using System.Text.Json;
using System.Text.Json.Nodes;

namespace FastPdf.Engine;

internal sealed record PageEdit(IReadOnlyList<byte[]> Streams, IReadOnlyList<MarkedPart> Marks);

/// <summary>The instructions of a page, updated together with any affected structure text.</summary>
/// <param name="Data">All streams of the page, one after the other.</param>
/// <param name="Ends">Where each stream ends.</param>
internal sealed record PageInstructions(string File, string Key, string Details, byte[] Data, IReadOnlyList<int> Ends)
{
    private const long MaxContentBytes = 200L << 20;

    public static async Task<PageInstructions> ReadAsync(Qpdf qpdf, string file, string? password, int page, CancellationToken ct)
    {
        var (key, contents) = ReadPage(await qpdf.RunAsync(["--json=2", "--json-key=pages", file], password, ct).ConfigureAwait(false), page);
        var wanted = contents.Append(key).Distinct().Select(r => $"--json-object={r.Replace(" R", "").Replace(' ', ',')}");
        var details = await qpdf.RunAsync(["--json=2", "--json-key=qpdf", "--json-stream-data=inline", "--decode-level=generalized", .. wanted, file], password, ct).ConfigureAwait(false);
        // In a damaged file anything can be where the instructions should be.
        List<int> ends;
        byte[] data;
        try { (data, ends) = ReadStreams(details, contents); }
        catch (Exception e) when (e is FormatException or InvalidOperationException and not ContentChangeException) { throw new InvalidDataException("The instructions cannot be read.", e); }
        return new PageInstructions(file, key, details, data, ends);
    }

    public async Task WriteAsync(Qpdf qpdf, string output, string? password, PageEdit edit, CancellationToken ct)
    {
        Dictionary<string, JsonObject> structure = [];
        if (edit.Marks.Any(m => m.Changed || m.RepeatedLayer))
        {
            var json = await qpdf.RunAsync(["--json=2", "--json-key=qpdf", "--json-stream-data=none", File], password, ct).ConfigureAwait(false);
            structure = StructureText.RemoveChanged(json, Key, edit.Marks, ct);
        }
        var update = $"{output}.json";
        try
        {
            await System.IO.File.WriteAllBytesAsync(update, MakeUpdate(edit.Streams, structure), ct).ConfigureAwait(false);
            await qpdf.RunAsync([File, $"--update-from-json={update}", output], password, ct).ConfigureAwait(false);
        }
        finally
        {
            System.IO.File.Delete(update);
        }
    }

    /// <summary>The names of the graphics settings of the page that certainly set no soft mask.</summary>
    public async Task<HashSet<string>> ReadPlainSettingsAsync(Qpdf qpdf, string? password, CancellationToken ct)
    {
        var json = await qpdf.RunAsync(["--json=2", "--json-key=qpdf", "--json-stream-data=none", File], password, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var objects = document.RootElement.GetProperty("qpdf")[1];
        JsonElement Follow(JsonElement value) => value.ValueKind == JsonValueKind.String && objects.TryGetProperty($"obj:{value.GetString()}", out var target)
            ? target.TryGetProperty("value", out var plain) ? plain : target.GetProperty("stream").GetProperty("dict")
            : value;
        JsonElement? Get(JsonElement dictionary, string key) =>
            dictionary.ValueKind == JsonValueKind.Object && dictionary.TryGetProperty(key, out var value) ? Follow(value) : null;

        // A page without resources of its own has those of the nearest node above it.
        JsonElement? node = Follow(objects.GetProperty($"obj:{Key}").GetProperty("value"));
        for (var i = 0; i < 64 && node is { } below && Get(below, "/Resources") is null; i++) node = Get(below, "/Parent");
        var result = new HashSet<string>();
        if (node is { } owner && Get(owner, "/Resources") is { } resources && Get(resources, "/ExtGState") is { ValueKind: JsonValueKind.Object } settings)
            foreach (var setting in settings.EnumerateObject())
            {
                var dictionary = Follow(setting.Value);
                if (dictionary.ValueKind != JsonValueKind.Object) continue;
                if (Get(dictionary, "/SMask") is not { } mask || mask.ValueKind == JsonValueKind.String && mask.GetString() == "/None")
                    result.Add(HiddenData.NameOf(setting.Name));
            }
        return result;
    }

    private static (string Page, string[] Contents) ReadPage(string json, int page)
    {
        using var document = JsonDocument.Parse(json);
        var pages = document.RootElement.GetProperty("pages");
        // In a damaged file the two libraries can see different pages.
        if (page >= pages.GetArrayLength()) throw new InvalidDataException("qpdf does not have this page.");
        var entry = pages[page];
        return (entry.GetProperty("object").GetString()!, [.. entry.GetProperty("contents").EnumerateArray().Select(c => c.GetString()!)]);
    }

    private static (byte[] Data, List<int> Ends) ReadStreams(string details, string[] contents)
    {
        using var document = JsonDocument.Parse(details);
        var objects = document.RootElement.GetProperty("qpdf")[1];
        using var data = new MemoryStream();
        var ends = new List<int>();
        foreach (var key in contents)
        {
            var stream = objects.GetProperty($"obj:{key}").GetProperty("stream");
            // What is left of the filters is what qpdf could not decode.
            if (stream.GetProperty("dict").TryGetProperty("/Filter", out _)) throw new ContentChangeException("這一頁的內容使用不支援的壓縮方式。");
            data.Write(stream.GetProperty("data").GetBytesFromBase64());
            data.WriteByte((byte)'\n');
            if (data.Length > MaxContentBytes) throw new ContentChangeException("這一頁的內容太大。");
            ends.Add((int)data.Length);
        }
        return (data.ToArray(), ends);
    }

    private byte[] MakeUpdate(IReadOnlyList<byte[]> streams, Dictionary<string, JsonObject> structure)
    {
        using var document = JsonDocument.Parse(Details);
        var parts = document.RootElement.GetProperty("qpdf");
        var (header, objects) = (parts[0], parts[1]);
        // New objects, because other pages may use the same instructions.
        var number = header.GetProperty("maxobjectid").GetInt32();
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("qpdf");
            writer.WriteStartObject();
            writer.WriteNumber("jsonversion", 2);
            writer.WriteString("pdfversion", header.GetProperty("pdfversion").GetString());
            writer.WriteBoolean("pushedinheritedpageresources", false);
            writer.WriteBoolean("calledgetallpages", false);
            writer.WriteNumber("maxobjectid", number + streams.Count);
            writer.WriteEndObject();
            writer.WriteStartObject();
            foreach (var (key, element) in structure)
            {
                writer.WriteStartObject(key);
                writer.WritePropertyName("value");
                element.WriteTo(writer);
                writer.WriteEndObject();
            }
            writer.WriteStartObject($"obj:{Key}");
            writer.WriteStartObject("value");
            foreach (var item in objects.GetProperty($"obj:{Key}").GetProperty("value").EnumerateObject())
                if (item.Name != "/Contents") item.WriteTo(writer);
            writer.WriteStartArray("/Contents");
            for (var i = 1; i <= streams.Count; i++) writer.WriteStringValue($"{number + i} 0 R");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
            for (var i = 0; i < streams.Count; i++)
            {
                writer.WriteStartObject($"obj:{number + i + 1} 0 R");
                writer.WriteStartObject("stream");
                writer.WriteBase64String("data", streams[i]);
                writer.WriteStartObject("dict");
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return output.ToArray();
    }
}
