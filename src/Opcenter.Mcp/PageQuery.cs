using System.Text.Json;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed record NavigationQuery(string Name, string[] Select, int Top = 10);

internal sealed record PageQuery(string[] Select, string? Filter = null, string? OrderBy = null,
    int Top = 20, int Skip = 0, bool Count = false, NavigationQuery[]? Expand = null)
{
    public void Validate(Type output) => Validate(Contract.Fields(output).Keys, null);

    public void Validate(Published endpoint, Endpoint? local = null)
    {
        if (!endpoint.OpenResult)
        {
            Validate(endpoint.ResultType?.Properties.Select(p => p.Name)
                ?? throw new ToolError("Missing result declaration."), endpoint);
            return;
        }
        if (local != null) { Validate(local.Output); return; }
        // No field list was published. Permit only plain explicit column names, never OData expressions.
        if (Select == null || Select.Any(s => string.IsNullOrEmpty(s) || s.Length > 128 ||
            char.IsDigit(s[0]) || s.Any(c => c != '_' && !char.IsLetterOrDigit(c))))
            throw new ToolError("Unspecified function output. Supply explicit column names.");
        Validate(Select, null);
    }

    private void Validate(IEnumerable<string> properties, Published? endpoint)
    {
        var fields = properties.ToHashSet(StringComparer.Ordinal);
        if (Select is not { Length: >= 1 and <= 32 } || Select.Distinct().Count() != Select.Length ||
            Select.Any(s => string.IsNullOrWhiteSpace(s) || !fields.Contains(s)))
            throw new ToolError("Select 1–32 distinct output fields from opcenter_describe.");
        if (Top is < 1 or > 100 || Skip is < 0 or > 100000 || Filter?.Length > 2000)
            throw new ToolError("Use top 1–100, skip 0–100000, and a filter of at most 2000 characters.");
        if (OrderBy != null)
        {
            var terms = OrderBy.Split(',', StringSplitOptions.TrimEntries);
            if (terms.Length > 8) throw new ToolError("Use at most eight sort fields.");
            foreach (var term in terms)
            {
                var parts = term.Split(' ');
                if (!fields.Contains(parts[0]) || parts.Length > 2 ||
                    parts.Length == 2 && parts[1] is not ("asc" or "desc"))
                    throw new ToolError("Use comma-separated fields with optional asc or desc.");
            }
        }
        if (Expand == null) return;
        if (endpoint?.Contract.Kind != ContractKind.Entity || Expand.Length is < 1 or > 4 ||
            Expand.Any(x => x == null) || Expand.Select(x => x.Name).Distinct().Count() != Expand.Length)
            throw new ToolError("Expand requires 1–4 distinct published entity navigations.");
        foreach (var nav in Expand)
        {
            var type = endpoint.ResultType!.NavigationProperties.FirstOrDefault(n => n.Name == nav.Name)?.Type;
            if (type == null || endpoint.TypeOf(type) is not { } related || nav.Top is < 1 or > 50 ||
                nav.Select is not { Length: >= 1 and <= 16 } || nav.Select.Distinct().Count() != nav.Select.Length ||
                nav.Select.Except(related.Properties.Select(p => p.Name)).Any())
                throw new ToolError("Check navigation name, 1–16 child fields and top 1–50 against opcenter_describe.");
        }
    }

    public string Encode(Published? endpoint = null)
    {
        var options = new Dictionary<string, string>
        {
            ["select"] = string.Join(",", Select),
            ["top"] = Top.ToString()
        };
        // Several OP Reading Functions reject even $skip=0 when there is no explicit sort.
        if (Skip > 0) options["skip"] = Skip.ToString();
        if (Count) options["count"] = "true";
        if (!string.IsNullOrWhiteSpace(Filter)) options["filter"] = Filter;
        if (OrderBy != null) options["orderby"] = OrderBy;
        if (Expand != null)
            options["expand"] = string.Join(",", Expand.Select(n =>
            {
                var many = endpoint!.ResultType!.NavigationProperties.Single(p => p.Name == n.Name)
                    .Type.StartsWith("Collection(", StringComparison.Ordinal);
                var limit = many ? $";$top={n.Top}" : "";
                return $"{n.Name}($select={string.Join(",", n.Select)}{limit})";
            }));
        return string.Join("&", options.Select(x => $"${x.Key}={Uri.EscapeDataString(x.Value)}"));
    }

    public object Result<T>(OpcenterReadResult<T> page)
    {
        if (!page.Succeeded) throw new ToolError("Opcenter rejected the read or returned no collection.",
            page.Error == null ? OpcenterErrorCategory.InvalidResponse : OpcenterErrorCategory.BusinessError);
        bool clipped = page.Value.Count > Top;
        var rows = page.Value.Take(Top).Select(item =>
        {
            var row = item is OpcenterRecord record ? record.ToObject<JsonElement>() :
                JsonSerializer.SerializeToElement(item, Contract.Json);
            var values = Project(row, Select);
            foreach (var nav in Expand ?? [])
            {
                if (!row.TryGetProperty(nav.Name, out var child) || child.ValueKind == JsonValueKind.Null) continue;
                if (child.ValueKind == JsonValueKind.Array)
                {
                    clipped |= child.GetArrayLength() > nav.Top;
                    values[nav.Name] = child.EnumerateArray().Take(nav.Top).Select(x => Project(x, nav.Select)).ToArray();
                }
                else values[nav.Name] = Project(child, nav.Select);
            }
            return values;
        }).ToArray();
        return new { rows, returned = rows.Length, count = page.Count,
            hasNextLink = !string.IsNullOrEmpty(page.NextLink), truncated = clipped };
    }

    private static Dictionary<string, object> Project(JsonElement row, string[] fields) =>
        row.EnumerateObject().Where(p => fields.Contains(p.Name)).ToDictionary(p => p.Name, p => (object)p.Value);
}
