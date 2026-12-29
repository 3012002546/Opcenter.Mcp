using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed partial class Tools
{
    private static readonly JsonSerializerOptions DiagnosticJson = new(JsonSerializerDefaults.Web);
    private readonly MetadataCache schemas = new(cacheMinutes);
    private OpcenterConnectionResult? lastProbe;

    [McpServerTool(Name = "opcenter_refresh_catalog", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("Reload remote contract documents and record changes. Specify either an App name or all=true for scheduled Apps. No business writes. Use opcenter_catalog_changes for the full change list.")]
    public Task<CallToolResult> RefreshCatalog(string? app = null, bool all = false, CancellationToken ct = default) =>
        Run("refresh", app == null ? "*" : AuditTarget(app, null), async () =>
        {
            if (discovery == null) throw new ToolError("Discovery is disabled.");
            if (all == (app != null)) throw new ToolError("Specify app or all=true.");
            var batch = await discovery.Refresh(app == null ? null : [app], "manual", ct);
            if (batch.Apps.Length > 1)
                return batch with { Apps = batch.Apps.Select(r => r with { Changes = [] }).ToArray() };
            return batch;
        }, ct);

    [McpServerTool(Name = "opcenter_catalog_changes", ReadOnly = true, OpenWorld = false)]
    [Description("List recorded added, removed or modified declarations, newest first. Optional app, kind (entity, command, function), since (ISO 8601), skip and take (1–100). Field prefixes +, - and ~ mean added, removed and modified.")]
    public Task<CallToolResult> Changes(string? app = null, string? kind = null, DateTimeOffset? since = null,
        int skip = 0, int take = 30) => Run("changes", app == null ? "*" : AuditTarget(app, null), () =>
    {
        if (discovery == null) throw new ToolError("Discovery is disabled.");
        if (skip < 0 || take is < 1 or > 100 || kind is not (null or "entity" or "command" or "function"))
            throw new ToolError("Invalid change filter or page.");
        var changes = discovery.History(app).Where(c => (kind == null || kind == c.Kind) &&
            (since == null || c.AtUtc >= since)).ToArray();
        return Task.FromResult<object>(new { total = changes.Length, skip, take, items = changes.Skip(skip).Take(take) });
    });

    private async Task<(OpcenterMetadata Model, DateTimeOffset At, bool Cached, bool Stale)> Schema(
        string app, bool refresh, CancellationToken ct)
    {
        if (discovery != null) return await discovery.Get(app, refresh, cacheMinutes, ct);
        var (model, at, cached) = await schemas.Get(app, refresh, ct);
        return (model, at, cached, false);
    }

    [McpServerTool(Name = "opcenter_get_capabilities", ReadOnly = true, OpenWorld = false)]
    [Description("Summarize local assemblies, Apps, contract counts and the most recent explicit probe. Never contacts OP. Verification applies only to the reported App and optional entity.")]
    public Task<CallToolResult> Capabilities() => Run("capabilities", null, () =>
    {
        var check = Volatile.Read(ref lastProbe);
        var status = connection.Mode != "Live" ? connection.Mode
            : check == null ? "NotChecked"
            : DateTimeOffset.UtcNow - check.CheckedAtUtc >= TimeSpan.FromMinutes(30) ? "Expired"
            : check.Succeeded ? "Verified" : "Failed";
        var enabled = connection.Enabled;
        return Task.FromResult<object>(new
        {
            mode = connection.Mode,
            connection = new { status, lastCheckedAt = check?.CheckedAtUtc, check?.App, check?.Entity, check?.Succeeded },
            assemblies = catalog.Scans.Select(scan =>
            {
                var entries = catalog.All.Where(e => e.Definition.Assembly == scan.Source).ToArray();
                return new
                {
                    name = scan.Name, entities = entries.Count(e => e.Kind == "entity"),
                    readingFunctions = entries.Count(e => e.Kind == "function"),
                    commands = entries.Count(e => e.Kind == "command"), issues = scan.Issues.Count
                };
            }),
            apps = catalog.All.Select(e => e.App).Union(discovery?.Apps ?? []).Order(StringComparer.Ordinal),
            discovery = new { enabled = discovery != null, loadMode = discovery?.LoadMode, validateBeforeCommand = discovery != null,
                published = discovery?.Remote().GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => new
                    { total = g.Count(), enabled = g.Count(e => e.Enabled) }),
                apps = discovery?.Status() },
            features = new { odata = enabled, readingFunction = enabled, command = enabled && (connection.Demo || discovery != null),
                commandConfirmationRequired = true, metadata = enabled, metadataCacheMinutes = cacheMinutes }
        });
    });

    [McpServerTool(Name = "opcenter_check_connection", ReadOnly = true)]
    [Description("Check one App using fresh OData metadata. Optional entity is an exact entity set name, without App prefix. Reads at most one row and reports only counts and stage timings. No business writes.")]
    public Task<CallToolResult> CheckConnection(string app, string? entity = null, CancellationToken ct = default) =>
        Run("check", AuditTarget(app, entity), async () =>
        {
            ValidateRemote(app, entity);
            var report = await OpcenterSdk.CheckConnectionAsync(app, entity, ct);
            Volatile.Write(ref lastProbe, report);
            return report;
        }, ct);

    [McpServerTool(Name = "opcenter_get_metadata", ReadOnly = true)]
    [Description("Read one App's OData V4 schema, not local DLLs. Default section entities lists published sets. Supply entity for its fields, keys and navigation, and optional fields to filter by exact name. Other sections: types, complex, enums, functions, actions. skip >= 0, take 1-100. refresh bypasses cache.")]
    public Task<CallToolResult> Metadata(string app, string? entity = null, string section = "entities",
        string[]? fields = null, int skip = 0, int take = 30, bool refresh = false, CancellationToken ct = default) =>
        Run("metadata", AuditTarget(app, entity), async () =>
        {
            ValidateRemote(app, entity, skip, take);
            if (section is not ("entities" or "types" or "complex" or "enums" or "functions" or "actions") ||
                (entity != null && section != "entities") || (fields != null && (entity == null || fields.Length is < 1 or > 100)))
                throw new ToolError("Use a supported section. Field selection requires entity and section=entities.");
            var (model, fetchedAt, cached, stale) = await Schema(app, refresh, ct);
            if (entity != null)
            {
                if (cached && !stale && discovery?.RefreshOnContractMismatch == true && discovery.Tracks(app) &&
                    (model.GetEntity(entity) is not { } known ||
                    fields != null && fields.Except(known.Properties.Concat(known.NavigationProperties).Select(p => p.Name)).Any()))
                    (model, fetchedAt, cached, stale) = await Schema(app, true, ct);
                var type = model.GetEntity(entity) ?? throw new ToolError("Entity set absent from this App's metadata.",
                    OpcenterErrorCategory.NotFound);
                var all = type.Properties.Select(p => new { field = p, navigation = false })
                    .Concat(type.NavigationProperties.Select(p => new { field = p, navigation = true })).ToArray();
                if (fields != null && fields.Except(all.Select(p => p.field.Name), StringComparer.Ordinal).Any())
                    throw new ToolError("Unknown property name in fields. List the entity fields first.");
                var rows = all.Where(p => fields == null || fields.Contains(p.field.Name))
                    .Select(p => new { p.field.Name, p.field.Type, p.field.Nullable, p.field.MaxLength, p.field.Precision,
                        p.field.Scale, p.navigation }).ToArray();
                return new { app, entity, entityType = type.Name, type.BaseType, type.Keys, fetchedAt, cached, stale,
                    total = rows.Length, skip, take, properties = rows.Skip(skip).Take(take) };
            }

            IEnumerable<object> items = section switch
            {
                "types" => model.EntityTypes,
                "complex" => model.ComplexTypes,
                "enums" => model.EnumTypes,
                "functions" => model.Functions,
                "actions" => model.Actions,
                _ => model.EntitySets.Select(e => new { e.Name, entityType = e.EntityType.Name })
            };
            var list = items.ToArray();
            return new { app, section, fetchedAt, cached, stale, total = list.Length, skip, take, items = list.Skip(skip).Take(take) };
        }, ct);

    [McpServerTool(Name = "opcenter_compare_metadata", ReadOnly = true)]
    [Description("Compare local SDK and plugin entries with one App's OData declarations. kind=entity, function or command. Omit entity for an overview or set entity to a published name without App prefix for field details. A missing declaration is not proof an OP operation is unavailable. No writes.")]
    public Task<CallToolResult> CompareMetadata(string app, string? entity = null, string kind = "entity",
        int skip = 0, int take = 30, bool refresh = false, CancellationToken ct = default) =>
        Run("compare", AuditTarget(app, entity), async () =>
        {
            ValidateRemote(app, entity, skip, take);
            if (kind is not ("entity" or "function" or "command")) throw new ToolError("Invalid contract kind.");
            var (model, fetchedAt, cached, stale) = await Schema(app, refresh, ct);
            if (discovery != null && !stale && catalog.Scans.Any(scan => scan.Source == typeof(OpcenterSdk).Assembly) &&
                !catalog.All.Any(e => e.App == app && e.Kind == kind && e.Definition.Assembly != typeof(OpcenterSdk).Assembly))
                return MetadataComparison.CompareSdk(OpcenterSdk.Catalog, app, entity, kind, skip, take, fetchedAt, cached);
            return MetadataComparison.Compare(catalog, model, entity, kind, skip, take, fetchedAt, cached, stale);
        }, ct);

    private static string? AuditTarget(string app, string? entity)
    {
        static bool Valid(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 256 &&
            name is not ("." or "..") && Uri.EscapeDataString(name) == name;
        if (!Valid(app) || (entity != null && !Valid(entity))) return null;
        return entity == null ? app : $"{app}.{entity}";
    }

    private void ValidateRemote(string app, string? entity, int skip = 0, int take = 30)
    {
        if (!connection.Enabled) throw new ToolError("Metadata requires Live or Demo mode.");
        if (AuditTarget(app, entity) == null) throw new ToolError("Use single App and entity names, never URLs or paths.");
        if (skip < 0 || take is < 1 or > 100) throw new ToolError("Use skip >= 0 and take 1–100.");
    }
}

// Lifetime is one configured service identity. No shared static cache across servers or users.
internal sealed class MetadataCache(int minutes, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, (OpcenterMetadata Model, DateTimeOffset At)> entries = new(StringComparer.Ordinal);

    public async Task<(OpcenterMetadata Model, DateTimeOffset At, bool Cached)> Get(
        string app, bool refresh, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!refresh && entries.TryGetValue(app, out var entry) && time.GetUtcNow() - entry.At < TimeSpan.FromMinutes(minutes))
                return (entry.Model, entry.At, true);
            entries.Remove(app);
            var model = await OpcenterSdk.GetMetadataAsync(app, ct);
            var at = time.GetUtcNow();
            if (minutes > 0)
            {
                if (entries.Count >= 16) entries.Remove(entries.MinBy(item => item.Value.At).Key);
                entries[app] = (model, at);
            }
            return (model, at, false);
        }
        finally { gate.Release(); }
    }
}
