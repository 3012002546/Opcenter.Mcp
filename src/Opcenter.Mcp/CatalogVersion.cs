using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed record RemoteContract(string Kind, string Name, string Version, string Source,
    SortedDictionary<string, string> Fields, bool Ambiguous = false);

internal sealed record CatalogVersion(string Version, RemoteContract[] Contracts, bool HasOpenApi)
{
    public static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static CatalogVersion Create(OpcenterMetadata model, byte[]? api)
    {
        var definitions = new Dictionary<(string, string), RemoteContract>();
        var structured = model.EntityTypes.Concat(model.ComplexTypes).ToDictionary(t => t.Name);
        var enums = model.EnumTypes.ToDictionary(e => e.Name);

        // Include types referenced by the signature. A change inside a nested command DTO invalidates a preview.
        string Signature(PropertyMetadata field)
        {
            var seen = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            pending.Enqueue(field.Type);
            while (pending.TryDequeue(out var name))
            {
                if (name.StartsWith("Collection(", StringComparison.Ordinal)) name = name[11..^1];
                if (seen.ContainsKey(name)) continue;
                if (structured.TryGetValue(name, out var type))
                {
                    seen[name] = Hash(type);
                    foreach (var child in type.Properties) pending.Enqueue(child.Type);
                }
                else if (enums.TryGetValue(name, out var e)) seen[name] = Hash(e);
            }
            return Hash(new { field, seen });
        }

        foreach (var set in model.EntitySets)
        {
            var type = set.EntityType;
            var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in type.Properties) fields.Add(p.Name, Signature(p));
            foreach (var p in type.NavigationProperties) fields.Add(p.Name, Hash(p));
            definitions.Add(("entity", set.Name), new("entity", set.Name,
                Hash(new { type.Name, type.BaseType, type.Keys, fields }), "metadata", fields));
        }
        foreach (var (kind, ops) in new[] { ("command", model.Actions), ("function", model.Functions) })
        {
            foreach (var group in ops.GroupBy(o => o.Name.Split('.').Last()))
            {
                var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
                var signatures = new List<string>();
                foreach (var op in group)
                {
                    var args = op.Parameters.Select(p => Signature(p)).ToArray();
                    for (var i = 0; i < args.Length; i++) fields[op.Parameters[i].Name] = args[i];
                    var result = op.ReturnType == null ? null : Signature(new("result", op.ReturnType, true));
                    signatures.Add(Hash(new { op.Name, op.IsBound, args, result }));
                }
                definitions.Add((kind, group.Key), new(kind, group.Key, Hash(signatures.Order(StringComparer.Ordinal)),
                    "metadata", fields, signatures.Count != 1 || group.First().IsBound));
            }
        }

        if (api != null) MergeOpenApi(model.App, definitions, api);
        var items = definitions.Values.OrderBy(c => c.Kind, StringComparer.Ordinal)
            .ThenBy(c => c.Name, StringComparer.Ordinal).ToArray();
        return new(Hash(items), items, api != null);
    }

    private static void MergeOpenApi(string app, Dictionary<(string, string), RemoteContract> definitions, byte[] bytes)
    {
        // The reader validates the document. Hash the original JSON too so vendor extensions and wrappers survive.
        var parsed = OpenApiDocument.Parse(Encoding.UTF8.GetString(bytes), "json",
            new OpenApiReaderSettings { LoadExternalRefs = false });
        if (parsed.Document?.Paths == null || parsed.Diagnostic?.Errors.Count > 0)
            throw new InvalidDataException("Invalid OpenAPI document.");
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (!root.TryGetProperty("paths", out var paths)) throw new InvalidDataException();
        foreach (var path in paths.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var route = path.Name.Trim('/');
            var prefix = route.LastIndexOf("/odata/", StringComparison.Ordinal);
            if (prefix >= 0)
            {
                if (route[..prefix].Split('/').Last() != app) continue;
                route = route[(prefix + 7)..];
            }
            else if (route.StartsWith("odata/", StringComparison.Ordinal)) route = route[6..];
            if (route.Contains('/') || route.StartsWith('$')) continue;
            foreach (var verb in new[] { "get", "post" })
            {
                if (!path.Value.TryGetProperty(verb, out var operation)) continue;
                var name = route.Split('(')[0];
                if (name.Length == 0 || name.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '.'))) continue;
                var kind = verb == "post" ? "command" :
                    route.Contains("(function=", StringComparison.Ordinal) || definitions.ContainsKey(("function", name))
                        ? "function" : "entity";
                definitions.TryGetValue((kind, name), out var old);
                if (kind == "entity" && old == null) continue;
                if (kind == "command" && (route != name || definitions.ContainsKey(("entity", name)) && old == null))
                    continue;
                var signature = OpenApiSignature(root, operation, path.Value);
                definitions[(kind, name)] = new(kind, name,
                    Hash(new { old = old?.Version, verb, path.Name, signature }),
                    old == null ? "openapi" : "metadata+openapi", old?.Fields ?? new(StringComparer.Ordinal),
                    old?.Ambiguous == true || old?.Source.Contains("openapi", StringComparison.Ordinal) == true);
            }
        }
    }

    private static string OpenApiSignature(JsonElement root, JsonElement operation, JsonElement path)
    {
        var refs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<JsonElement>();
        queue.Enqueue(operation);
        if (path.TryGetProperty("parameters", out var parameters)) queue.Enqueue(parameters);
        else parameters = default;
        while (queue.TryDequeue(out var node))
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) queue.Enqueue(item);
            if (node.ValueKind != JsonValueKind.Object) continue;
            foreach (var member in node.EnumerateObject())
            {
                if (member.Name != "$ref") { queue.Enqueue(member.Value); continue; }
                var pointer = member.Value.GetString();
                if (pointer == null || !pointer.StartsWith("#/", StringComparison.Ordinal)) throw new InvalidDataException();
                if (refs.ContainsKey(pointer)) continue;
                var target = root;
                foreach (var part in pointer[2..].Split('/'))
                    if (!target.TryGetProperty(part.Replace("~1", "/").Replace("~0", "~"), out target))
                        throw new InvalidDataException();
                refs.Add(pointer, Hash(target));
                queue.Enqueue(target);
            }
        }
        return Hash(new { operation, parameters = parameters.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : parameters, refs });
    }
}
