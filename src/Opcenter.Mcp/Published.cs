using System.Text.Json;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

// SDK declarations are authoritative. Project DTOs supply optional documentation only.
internal sealed record Published(OpcenterContract Contract, OpcenterMetadata Metadata, bool Stale, bool HasOpenApi = true)
{
    public string Kind => CatalogDiscovery.Kind(Contract.Kind);
    public string Target => $"{Contract.App}.{Contract.Name}";
    public string? Issue => Contract.Issue ?? (Kind == "command" && !HasOpenApi
        ? "Command verification requires OpenAPI." : null);
    public bool Enabled => !Stale && Issue == null && Contract.Model != null;

    public EntityMetadata? TypeOf(string type)
    {
        var name = Element(type);
        return Metadata.EntityTypes.Concat(Metadata.ComplexTypes).FirstOrDefault(m => m.Name == name);
    }

    private static string Element(string type) => type.StartsWith("Collection(", StringComparison.Ordinal)
        ? type[11..^1] : type;

    public EntityMetadata? ResultType => Contract.Kind == ContractKind.Entity ? Contract.Model :
        Contract.Operations.FirstOrDefault()?.ReturnType is { } type ? TypeOf(type) : null;

    // Some OP functions publish IQueryable as an empty EDM type, even for known SDK rows.
    public bool OpenResult => Kind == "function" &&
        Contract.Operations.FirstOrDefault()?.ReturnType == "Collection(System.Linq.IQueryable)" &&
        ResultType?.Properties.Any() != true;

    public JsonElement Validate(JsonElement args)
    {
        if (!Enabled) throw new ToolError("Cannot verify the published operation. Refresh and describe it first.");
        try { return Contract.Validate(args); }
        catch (ArgumentException e) { throw new ToolError(e.Message); }
    }

    public object Describe(Endpoint? local, bool comments)
    {
        var input = Contract.Kind == ContractKind.Entity ? null : Contract.Model;
        var output = ResultType;
        var remaining = 180;
        object[] Fields(EntityMetadata type, int depth, bool request)
        {
            var fields = new List<object>();
            foreach (var p in type.Properties)
            {
                if (--remaining < 0) break;
                fields.Add(new
                {
                    name = p.Name, type = p.Type, nullable = p.Nullable, maxLength = p.MaxLength,
                    required = request && depth == 0 ? Contract.Required.Contains(p.Name) : (bool?)null,
                    fields = depth < 2 && TypeOf(p.Type) is { } nested ? Fields(nested, depth + 1, request) : null
                });
            }
            return fields.ToArray();
        }

        var budget = 32;
        object Sample(PropertyMetadata field, int depth)
        {
            var name = Element(field.Type);
            object value = name switch
            {
                "Edm.Guid" => "00000000-0000-0000-0000-000000000001",
                "Edm.DateTimeOffset" => "2026-01-01T00:00:00Z",
                "Edm.Date" => "2026-01-01",
                "Edm.Boolean" => false,
                "Edm.Int16" or "Edm.Int32" or "Edm.Int64" or "Edm.Double" or "Edm.Decimal" or
                    "Edm.Single" or "Edm.Byte" or "Edm.SByte" => 1,
                _ when TypeOf(name) is { } nested && depth < 3 => Example(nested, depth + 1),
                _ => Metadata.EnumTypes.FirstOrDefault(t => t.Name == name)?.Members.Keys.FirstOrDefault()
                    ?? $"<{field.Name}>"
            };
            return name == field.Type ? value : new[] { value };
        }

        Dictionary<string, object> Example(EntityMetadata type, int depth)
        {
            var sample = new Dictionary<string, object>();
            foreach (var field in type.Properties.OrderByDescending(f => depth == 0 && Contract.Required.Contains(f.Name)))
            {
                if (field.Name.EndsWith("Flag0", StringComparison.Ordinal)) continue;
                if (--budget < 0) break;
                sample[field.Name] = Sample(field, depth);
            }
            return sample;
        }

        var localType = Kind == "entity" ? local?.Output : local?.Input;
        var localFields = localType == null ? null : global::Opcenter.Mcp.Contract.Fields(localType);
        var names = Contract.Model?.Properties.Select(x => x.Name).ToArray() ?? [];
        var compared = names.Concat(Contract.Model?.NavigationProperties.Select(n => n.Name) ?? []).ToArray();
        var conflicts = localFields == null || Contract.Model == null ? [] :
            MetadataComparison.Conflicts(localFields, Contract.Model);
        var onlyLocal = localFields?.Keys.Except(compared).ToArray() ?? [];
        var onlyPublished = localFields == null ? [] : compared.Except(localFields.Keys).ToArray();
        return new
        {
            kind = Kind, target = Target, enabled = Enabled, stale = Stale, issue = Issue,
            assembly = local?.Definition.Assembly.GetName().Name,
            summary = comments ? local?.Summary ?? Contract.Summary ?? Contract.Description : null,
            declaration = new { source = Contract.Source, version = Contract.ContractVersion, fields = names,
                stale = Stale, ambiguous = Contract.Issue != null },
            conflict = Contract.Issue != null || conflicts.Length > 0 || onlyLocal.Length > 0 || onlyPublished.Length > 0,
            localDifferences = localFields == null ? null : new
            {
                onlyLocal = onlyLocal.Take(32), onlyPublished = onlyPublished.Take(32), different = conflicts.Take(32)
            },
            required = Contract.Required,
            parameters = input == null ? null : Fields(input, 0, true),
            outputSource = OpenResult ? local == null ? "unspecified" : "local" : "published",
            output = OpenResult && local != null ? global::Opcenter.Mcp.Contract.Describe(local.Output, false, comments)
                : output == null ? null : Fields(output, 0, false),
            returnType = Contract.Operations.FirstOrDefault()?.ReturnType,
            navigation = output?.NavigationProperties.Take(16).Select(n => new
                { name = n.Name, type = n.Type, fields = TypeOf(n.Type)?.Properties.Take(24).Select(p => p.Name) }),
            example = input == null ? null : new { target = Target, parameters = Example(input, 0) },
            truncated = remaining < 0 || budget < 0 || output?.NavigationProperties.Count > 16
        };
    }
}
