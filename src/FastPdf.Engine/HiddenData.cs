using System.Text.Json;

namespace FastPdf.Engine;

/// <summary>
/// Takes data out of a file that does not show on a page but travels with it: what the program that made it keeps for
/// itself, descriptions of pictures, attached files, small previews and actions.
/// </summary>
internal static class HiddenData
{
    private static readonly HashSet<string> Everywhere = ["/Metadata", "/PieceInfo", "/AF"];
    private static readonly HashSet<string> OnPages = ["/Thumb", "/AA", "/B", "/Annots", "/LastModified", "/StructParents", "/Tabs", "/SeparationInfo"];

    /// <summary>The names in these belong to the page, so there they do not mean what they mean elsewhere.</summary>
    private static readonly HashSet<string> NamesOfThePage = ["/Font", "/XObject", "/ExtGState", "/ColorSpace", "/Pattern", "/Shading", "/Properties"];

    /// <summary>Writes the output only when there is something to take out. Returns whether it did.</summary>
    public static async Task<bool> RemoveAsync(Qpdf qpdf, string input, string output, CancellationToken ct)
    {
        var json = await qpdf.RunAsync(["--json=2", "--json-key=qpdf", "--json-stream-data=none", input], null, ct).ConfigureAwait(false);
        if (MakeUpdate(json) is not { } update) return false;
        var file = $"{output}.json";
        try
        {
            await File.WriteAllBytesAsync(file, update, ct).ConfigureAwait(false);
            await qpdf.RunAsync([input, $"--update-from-json={file}", output], null, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static byte[]? MakeUpdate(string json)
    {
        using var document = JsonDocument.Parse(json);
        var parts = document.RootElement.GetProperty("qpdf");
        var changed = parts[1].EnumerateObject().Where(o => Finds(o.Value, false)).ToArray();
        if (changed.Length == 0) return null;
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("qpdf");
            parts[0].WriteTo(writer);
            writer.WriteStartObject();
            foreach (var item in changed)
            {
                writer.WritePropertyName(item.Name);
                Write(writer, item.Value, false);
            }
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return output.ToArray();
    }

    private static bool IsPage(JsonElement value) => value.TryGetProperty("/Type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "/Page";

    private static bool Drops(string name, bool page, bool names) => !names && (Everywhere.Contains(name) || page && OnPages.Contains(name));

    private static bool Finds(JsonElement value, bool names)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().Any(v => Finds(v, false));
        if (value.ValueKind != JsonValueKind.Object) return false;
        var page = IsPage(value);
        return value.EnumerateObject().Any(p => Drops(p.Name, page, names) || Finds(p.Value, NamesOfThePage.Contains(p.Name)));
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value, bool names)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray()) Write(writer, item, false);
            writer.WriteEndArray();
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var page = IsPage(value);
            writer.WriteStartObject();
            foreach (var item in value.EnumerateObject())
            {
                if (Drops(item.Name, page, names)) continue;
                writer.WritePropertyName(item.Name);
                Write(writer, item.Value, NamesOfThePage.Contains(item.Name));
            }
            writer.WriteEndObject();
        }
        else value.WriteTo(writer);
    }
}
