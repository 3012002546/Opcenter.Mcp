using System.Text.Json;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed record PageQuery(string[] Select, string? Filter = null, string? OrderBy = null,
    int Top = 20, int Skip = 0, bool Count = false)
{
    public void Validate(Type output)
    {
        var fields = Contract.Fields(output);
        if (Select is not { Length: >= 1 and <= 32 } || Select.Distinct().Count() != Select.Length ||
            Select.Any(s => string.IsNullOrEmpty(s) || !fields.ContainsKey(s)))
            throw new ToolError("Select 1–32 distinct output fields from opcenter_describe.");
        if (Top is < 1 or > 100 || Skip is < 0 or > 100000 || Filter?.Length > 2000)
            throw new ToolError("Use top 1–100, skip 0–100000, and a filter of at most 2000 characters.");
        if (OrderBy != null)
        {
            var parts = OrderBy.Split(' ');
            if (!fields.ContainsKey(parts[0]) || parts.Length > 2 ||
                parts.Length == 2 && parts[1] is not ("asc" or "desc"))
                throw new ToolError("orderBy must be a field name optionally followed by asc or desc.");
        }
    }

    public string Encode()
    {
        var options = new Dictionary<string, string>
        {
            ["select"] = string.Join(",", Select),
            ["top"] = Top.ToString(),
            ["skip"] = Skip.ToString()
        };
        if (Count) options["count"] = "true";
        if (!string.IsNullOrWhiteSpace(Filter)) options["filter"] = Filter;
        if (OrderBy != null) options["orderby"] = OrderBy;
        return string.Join("&", options.Select(x => $"${x.Key}={Uri.EscapeDataString(x.Value)}"));
    }

    public object Result<T>(OpcenterReadResult<T> page)
    {
        if (!page.Succeeded) throw new ToolError("Opcenter rejected the read or returned no collection.",
            page.Error == null ? OpcenterErrorCategory.InvalidResponse : OpcenterErrorCategory.BusinessError);
        // Enforce the projection again even if the upstream ignores $select or $top.
        var rows = page.Value.Take(Top).Select(item =>
        {
            var row = JsonSerializer.SerializeToElement(item, Contract.Json);
            return row.EnumerateObject().Where(p => Select.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value);
        }).ToArray();
        return new
        {
            rows, returned = rows.Length, count = page.Count,
            hasNextLink = !string.IsNullOrEmpty(page.NextLink),
            truncated = page.Value.Count > Top
        };
    }
}
