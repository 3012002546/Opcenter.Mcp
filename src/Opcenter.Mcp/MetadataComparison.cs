using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal static class MetadataComparison
{
    private sealed record Declaration(string Type, PropertyMetadata[] Properties, string[] Navigation, bool Comparable);

    private sealed record FieldDiff(string Name, string Status, string[] Differences, string[] Unknown,
        object? Local, PropertyMetadata? Remote, bool Navigation);

    public static object CompareSdk(OpcenterCatalog sdk, string app, string? name, string kind,
        int skip, int take, DateTimeOffset fetchedAt, bool cached)
    {
        if (!sdk.Apps.TryGetValue(app, out var loaded)) throw new ToolError("Refresh the App first.");
        var changes = sdk.CompareWithBuiltIn().Where(d => d.App == app && CatalogDiscovery.Kind(d.Kind) == kind)
            .ToLookup(d => d.Name);
        var published = loaded.Contracts.Where(c => CatalogDiscovery.Kind(c.Kind) == kind).ToDictionary(c => c.Name);
        var names = published.Keys.Union(changes.Select(c => c.Key)).Order(StringComparer.Ordinal).ToArray();
        string Status(string key)
        {
            if (published.GetValueOrDefault(key)?.Issue != null || changes[key].Any(c => c.Path == "$unknown")) return "Unknown";
            if (changes[key].FirstOrDefault(d => d.Path == "$endpoint") is { } d)
                return d.Before == null ? "MissingLocal" : "NotDeclared";
            return changes.Contains(key) ? "Different" : "Match";
        }
        if (name == null)
            return new { app, kind, fetchedAt, cached, stale = false, total = names.Length, skip, take,
                items = names.Skip(skip).Take(take).Select(n => new { name = n, status = Status(n), differences = changes[n].Count() }) };
        if (!names.Contains(name)) throw new ToolError("Unknown endpoint.", OpcenterErrorCategory.NotFound);
        var fields = changes[name].ToArray();
        return new { app, kind, name, status = Status(name), fetchedAt, cached, stale = false, total = fields.Length,
            skip, take, fields = fields.Skip(skip).Take(take).Select(d => new { name = d.Path, local = d.Before, remote = d.After }) };
    }

    public static object Compare(Catalog catalog, OpcenterMetadata model, string? name, string kind,
        int skip, int take, DateTimeOffset fetchedAt, bool cached, bool stale = false)
    {
        var local = catalog.All.Where(e => e.App == model.App && e.Kind == kind)
            .ToDictionary(e => e.Name, StringComparer.Ordinal);
        var remote = Declarations(model, kind);
        if (name == null)
        {
            var names = local.Keys.Union(remote.Keys).Order(StringComparer.Ordinal).ToArray();
            var items = names.Skip(skip).Take(take).Select(n =>
            {
                var (status, fields) = Inspect(n);
                return new
                {
                    name = n, status, localType = local.GetValueOrDefault(n)?.Definition.Name,
                    remoteType = remote.GetValueOrDefault(n)?.Type,
                    differences = fields.Count(f => f.Differences.Length > 0),
                    unknown = fields.Count(f => f.Unknown.Length > 0)
                };
            });
            return new { model.App, kind, fetchedAt, cached, stale, total = names.Length, skip, take, items };
        }
        if (!local.ContainsKey(name) && !remote.ContainsKey(name))
            throw new ToolError("No matching local or remote name.", OpcenterErrorCategory.NotFound);
        var (state, rows) = Inspect(name);
        return new
        {
            model.App, kind, name, status = state, fetchedAt, cached, stale,
            localType = local.GetValueOrDefault(name)?.Definition.FullName, remoteType = remote.GetValueOrDefault(name)?.Type,
            total = rows.Length, skip, take, fields = rows.Skip(skip).Take(take)
        };

        (string Status, FieldDiff[] Fields) Inspect(string key)
        {
            if (!local.TryGetValue(key, out var entry)) return ("MissingLocal", []);
            if (!remote.TryGetValue(key, out var declaration))
                return (kind == "entity" ? "MissingRemote" : "NotDeclared", []);
            if (!declaration.Comparable) return ("Unknown", []);
            var properties = Contract.Fields(entry.Input ?? entry.Output);
            var published = declaration.Properties.ToDictionary(f => f.Name, StringComparer.Ordinal);
            var fields = properties.Keys.Union(published.Keys).Order(StringComparer.Ordinal)
                .Select(n => CompareField(n, properties.GetValueOrDefault(n), published.GetValueOrDefault(n),
                    declaration.Navigation.Contains(n))).ToArray();
            var status = fields.Any(f => f.Differences.Length != 0) ? "Different" :
                fields.Any(f => f.Unknown.Length != 0) ? "Unknown" : "Match";
            return (status, fields);
        }
    }

    private static Dictionary<string, Declaration> Declarations(OpcenterMetadata model, string kind)
    {
        if (kind == "entity")
            return model.EntitySets.ToDictionary(e => e.Name, e => new Declaration(e.EntityType.Name,
                e.EntityType.Properties.Concat(e.EntityType.NavigationProperties).ToArray(),
                e.EntityType.NavigationProperties.Select(n => n.Name).ToArray(), true), StringComparer.Ordinal);

        // Overloads, bound operations and unresolved OP wrappers do not establish a DTO mapping.
        var operations = kind == "function" ? model.Functions : model.Actions;
        return operations.SelectMany(o => o.Imports.DefaultIfEmpty(o.Name.Split('.').Last()).Select(alias => (alias, o)))
            .GroupBy(x => x.alias, x => x.o, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
        {
            var op = g.First();
            if (g.Count() != 1 || op.IsBound) return new Declaration(op.Name, [], [], false);
            var parameters = op.Parameters;
            if (parameters.Count >= 1 && parameters[0].Name == kind)
            {
                var wrapper = model.ComplexTypes.FirstOrDefault(c => c.Name == parameters[0].Type);
                if (wrapper == null) return new Declaration(op.Name, [], [], false);
                parameters = wrapper.Properties;
            }
            return new Declaration(op.Name, parameters.ToArray(), [], true);
        }, StringComparer.Ordinal);
    }

    internal static string[] Conflicts(Dictionary<string, PropertyInfo> local, EntityMetadata model) =>
        model.Properties.Concat(model.NavigationProperties)
            .Where(p => local.TryGetValue(p.Name, out var field) &&
                CompareField(p.Name, field, p, model.NavigationProperties.Contains(p)).Status == "Different")
            .Select(p => p.Name).ToArray();

    private static FieldDiff CompareField(string name, PropertyInfo? property, PropertyMetadata? remote, bool navigation)
    {
        if (property == null) return new(name, "MissingLocal", ["MissingLocal"], [], null, remote, navigation);
        var raw = property.PropertyType;
        var type = Nullable.GetUnderlyingType(raw) ?? raw;
        var element = Element(type);
        var scalar = element ?? type;
        var edm = EdmName(scalar);
        if (element != null && edm != null) edm = $"Collection({edm})";
        bool? nullable = raw.IsValueType ? type != raw : new NullabilityInfoContext().Create(property).ReadState switch
        {
            NullabilityState.Nullable => true, NullabilityState.NotNull => false, _ => null
        };
        var length = property.GetCustomAttribute<MaxLengthAttribute>()?.Length ??
            property.GetCustomAttribute<StringLengthAttribute>()?.MaximumLength;
        if (length < 0) length = null;
        var local = new { type = raw.Name, edm, nullable, maxLength = length };
        if (remote == null) return new(name, "MissingRemote", ["MissingRemote"], [], local, null, false);
        var differences = new List<string>();
        var unknown = new List<string>();
        if (edm == null) unknown.Add("Type");
        else if (edm != remote.Type) differences.Add("Type");
        if (nullable == null) unknown.Add("Nullable");
        else if (nullable != remote.Nullable) differences.Add("Nullable");
        if (length != remote.MaxLength)
        {
            if (length == null || remote.MaxLength == null) unknown.Add("MaxLength");
            else differences.Add("MaxLength");
        }
        if (remote.Precision.HasValue) unknown.Add("Precision");
        if (remote.Scale.HasValue) unknown.Add("Scale");
        var localNavigation = IsEntity(scalar);
        if (localNavigation != navigation)
        {
            if (localNavigation || edm != null) differences.Add("Navigation");
            else unknown.Add("Navigation");
        }
        var state = differences.Count > 0 ? "Different" : unknown.Count > 0 ? "Unknown" : "Match";
        return new(name, state, differences.ToArray(), unknown.ToArray(), local, remote, navigation);
    }

    private static bool IsEntity(Type type)
    {
        for (var parent = type.BaseType; parent != null; parent = parent.BaseType)
            if (parent.IsGenericType && (parent.GetGenericTypeDefinition() == typeof(Entity<>) ||
                parent.GetGenericTypeDefinition() == typeof(QueryableEntity<>))) return true;
        return false;
    }

    private static Type? Element(Type type)
    {
        if (type == typeof(string) || type == typeof(byte[])) return null;
        return type.GetInterfaces().Prepend(type).FirstOrDefault(t =>
            t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GenericTypeArguments[0];
    }

    private static string? EdmName(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(Guid)) return "Edm.Guid";
        if (type == typeof(byte[])) return "Edm.Binary";
        if (type == typeof(DateTimeOffset)) return "Edm.DateTimeOffset";
        if (type == typeof(DateOnly)) return "Edm.Date";
        if (type == typeof(TimeOnly)) return "Edm.TimeOfDay";
        if (type == typeof(TimeSpan)) return "Edm.Duration";
        if (type.IsEnum) return null;
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean or TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or
            TypeCode.Int64 or TypeCode.Decimal or TypeCode.Double or TypeCode.Single or TypeCode.String => "Edm." + type.Name,
            _ => null
        };
    }
}
