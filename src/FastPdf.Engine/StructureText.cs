using System.Text.Json.Nodes;

namespace FastPdf.Engine;

/// <summary>Finds the structure elements that describe changed text, checking the page's parent tree in both directions.</summary>
internal sealed class StructureText(JsonObject objects, string page, CancellationToken ct)
{
    [Flags]
    private enum Scope { None = 0, Changed = 1, Other = 2 }

    private readonly HashSet<int> _changed = [];
    private readonly HashSet<int> _found = [];
    private readonly HashSet<string> _retained = [];
    private readonly HashSet<JsonNode> _seen = [];
    private readonly Dictionary<string, JsonObject> _updates = [];
    private JsonArray _parents = null!;

    public static Dictionary<string, JsonObject> RemoveChanged(string json, string page, IReadOnlyList<MarkedPart> marks, CancellationToken ct)
    {
        var objects = JsonNode.Parse(json)?["qpdf"]?[1] as JsonObject ?? throw Unclear();
        var tree = new StructureText(objects, page, ct);
        tree.Find(marks);
        return tree._updates;
    }

    private static InvalidDataException Unclear() => new("The structure text cannot be matched to the change.");
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
    private static int Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var n) && n >= 0 ? n : throw Unclear();
    private static bool HasCopy(JsonObject dict) => dict.ContainsKey("/ActualText") || dict.ContainsKey("/Alt");

    private JsonNode? Follow(JsonNode? node) => Text(node) is { } key && key.EndsWith(" R", StringComparison.Ordinal)
        ? objects[$"obj:{key}"]?["value"] ?? throw Unclear() : node;

    private void Find(IReadOnlyList<MarkedPart> marks)
    {
        var owner = objects[$"obj:{page}"]?["value"] as JsonObject ?? throw Unclear();
        var catalog = Follow(objects["trailer"]?["value"]?["/Root"]) as JsonObject ?? throw Unclear();
        var root = catalog["/StructTreeRoot"];
        var names = new Dictionary<string, JsonNode?>();
        if (marks.Any(m => m.Property is not null))
        {
            var node = owner;
            for (var i = 0; i < 64 && node["/Resources"] is null; i++)
                node = Follow(node["/Parent"]) as JsonObject ?? throw Unclear();
            var resources = Follow(node["/Resources"]) as JsonObject ?? throw Unclear();
            if (Follow(resources["/Properties"]) is JsonObject properties)
                foreach (var (name, property) in properties)
                    if (!names.TryAdd(HiddenData.NameOf(name), property)) throw Unclear();
        }

        // Two distinct marked parts on this page must not claim the same changed ID.
        var seen = new HashSet<int>();
        var shared = new HashSet<int>();
        var changingText = marks.Any(m => m.Changed);
        foreach (var mark in marks)
        {
            ct.ThrowIfCancellationRequested();
            if (!changingText && !mark.RepeatedLayer) continue;
            var id = mark.Id;
            if (mark.Property is { } name)
            {
                if (Follow(names.GetValueOrDefault(name)) is not JsonObject properties) throw Unclear();
                // Moving a picture repeats the reference at its new place. Only a pure layer may be repeated.
                if (mark.RepeatedLayer && (Text(Follow(properties["/Type"])) is not ("/OCG" or "/OCMD")
                    || properties.ContainsKey("/MCID") || HasCopy(properties))) throw Unclear();
                // Resource dictionaries can also serve other pages. Never rewrite a shared alternative.
                if (mark.Changed && HasCopy(properties)) throw Unclear();
                if (properties["/MCID"] is { } number) id = Number(Follow(number));
            }
            if (id is not { } index) continue;
            if (!seen.Add(index)) shared.Add(index);
            if (mark.Changed) _changed.Add(index);
        }
        if (_changed.Count == 0 || root is null && owner["/StructParents"] is null) return;
        if (shared.Overlaps(_changed) || Text(root) is not { } key || Follow(root) is not JsonObject structure) throw Unclear();
        _parents = Parents(structure["/ParentTree"], Number(Follow(owner["/StructParents"])));
        Visit(structure["/K"], key, null, 0);
        if (!_found.SetEquals(_changed)) throw Unclear();
    }

    /// <summary>Look up the page's array of parents in a number tree, including indirect /Kids and /Nums.</summary>
    private JsonArray Parents(JsonNode? root, int key)
    {
        JsonArray? result = null;
        var keys = new HashSet<int>();
        var pending = new Stack<JsonNode?>();
        pending.Push(root);
        while (pending.TryPop(out var entry))
        {
            ct.ThrowIfCancellationRequested();
            if (Follow(entry) is not JsonObject node || !_seen.Add(node)) throw Unclear();
            if (Follow(node["/Kids"]) is JsonArray kids && node["/Nums"] is null)
            {
                if (!_seen.Add(kids)) throw Unclear();
                foreach (var child in kids) pending.Push(child);
                continue;
            }
            if (node["/Kids"] is not null || Follow(node["/Nums"]) is not JsonArray pairs || pairs.Count % 2 != 0 || !_seen.Add(pairs)) throw Unclear();
            for (var i = 0; i < pairs.Count; i += 2)
            {
                ct.ThrowIfCancellationRequested();
                var number = Number(pairs[i]);
                if (!keys.Add(number)) throw Unclear();
                var value = pairs[i + 1];
                if (Follow(value) is JsonArray slots)
                {
                    if (!_seen.Add(slots)) throw Unclear();
                    if (number == key) result = slots;
                    // Every other page and every unchanged mark must keep its own descriptions.
                    for (var at = 0; at < slots.Count; at++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (number == key && _changed.Contains(at)) continue;
                        if (Text(slots[at]) is { } reference) _retained.Add(reference);
                    }
                }
                else if (Text(value) is { } reference) _retained.Add(reference);
            }
        }
        return result ?? throw Unclear();
    }

    /// <summary>Only an entire affected subtree can lose its alternative. A mixed description cannot be split reliably.</summary>
    private Scope Visit(JsonNode? item, string parent, string? owner, int depth)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > 128) throw Unclear();
        var node = Follow(item);
        if (node is null) return Scope.Other;
        if (node is JsonValue) return Leaf(owner, Number(node), parent);
        if (!_seen.Add(node)) throw Unclear();
        if (node is JsonArray kids)
        {
            var scope = Scope.None;
            foreach (var kid in kids) scope |= Visit(kid, parent, owner, depth + 1);
            return scope == Scope.None ? Scope.Other : scope;
        }

        var element = (JsonObject)node;
        var type = Text(element["/Type"]);
        if (type == "/OBJR" || type == "/MCR" && element["/Stm"] is not null) return Scope.Other;
        if (type == "/MCR") return Leaf(element["/Pg"] is { } target ? Text(target) : owner, Number(Follow(element["/MCID"])), parent);
        if (type is not (null or "/StructElem") || element["/S"] is null || Text(item) is not { } reference ||
            Text(element["/P"]) != parent) throw Unclear();
        var contents = Visit(element["/K"], reference, Text(element["/Pg"]), depth + 1);
        if ((contents & Scope.Changed) != 0 && HasCopy(element))
        {
            if (contents != Scope.Changed || _retained.Contains(reference)) throw Unclear();
            element.Remove("/ActualText");
            element.Remove("/Alt");
            _updates.Add($"obj:{reference}", element);
        }
        return contents;
    }

    private Scope Leaf(string? owner, int id, string parent)
    {
        if (!_changed.Contains(id)) return Scope.Other;
        if (owner is null) throw Unclear();
        if (owner != page) return Scope.Other;
        if (!_found.Add(id) || id >= _parents.Count || Text(_parents[id]) != parent) throw Unclear();
        return Scope.Changed;
    }
}
