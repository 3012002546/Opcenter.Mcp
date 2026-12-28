using System.Text.Json;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed class DiscoverySettings
{
    public bool Enabled { get; init; } = true;
    public bool RefreshOnStartup { get; init; } = true;
    public int RefreshIntervalMinutes { get; init; } = 5;
    public bool RefreshOnContractMismatch { get; init; } = true;
    public bool ValidateBeforeCommand { get; init; } = true;
    public bool KeepLastValidSnapshot { get; init; } = true;
    public int ChangeHistoryDays { get; init; } = 30;
    public string[] Apps { get; init; } = [];
    public bool LoadOpenApi { get; init; } = true;
    public bool RequireOpenApi { get; init; }
    public string OpenApiPath { get; init; } = "odata/$openapi";

    public void Validate()
    {
        if (RefreshIntervalMinutes is < 1 or > 1440 || ChangeHistoryDays is < 1 or > 3650 ||
            OpenApiPath is not ("odata/$openapi" or "$openapi") || RequireOpenApi && !LoadOpenApi ||
            Apps.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 256 || a is "." or ".." || Uri.EscapeDataString(a) != a))
            throw new InvalidOperationException("Invalid Discovery settings. Check Apps, OpenApiPath, refresh interval and retention.");
    }
}

internal sealed record ContractChange(string App, DateTimeOffset AtUtc, string Trigger, string Kind, string Name,
    string Change, string? Before, string? After, string[] Fields);
internal sealed record RefreshReport(string App, bool Succeeded, bool Baseline, bool Changed, string? Version,
    DateTimeOffset CheckedAt, DateTimeOffset? LastSuccess, bool Stale, bool HasOpenApi, int ChangeCount,
    ContractChange[] Changes, OpcenterFailure? Failure);
internal sealed record RefreshBatch(bool Succeeded, RefreshReport[] Apps);

internal sealed class CatalogDiscovery
{
    private sealed record Journal(CatalogVersion? Latest, ContractChange[] Changes);
    private sealed record Snapshot(OpcenterMetadata Model, DiscoveryTransport.Documents Files, CatalogVersion Catalog);
    private sealed record State(Snapshot? Snapshot, Journal Journal, RefreshReport? Report);
    private sealed class Slot(string path)
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly string Path = path;
        public bool NeedsRestore;
        public volatile State Current = new(null, new(null, []), null);
    }

    private readonly DiscoverySettings settings;
    private readonly DiscoveryTransport transport;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Slot> slots;
    public string[] Apps { get; }
    public bool ValidateBeforeCommand => settings.ValidateBeforeCommand;
    public bool RefreshOnContractMismatch => settings.RefreshOnContractMismatch;
    public bool Tracks(string app) => slots.ContainsKey(app);

    public CatalogDiscovery(DiscoverySettings settings, Connection connection, Catalog catalog,
        DiscoveryTransport transport, TimeProvider? clock = null)
    {
        settings.Validate();
        this.settings = settings;
        this.transport = transport;
        this.clock = clock ?? TimeProvider.System;
        var registered = catalog.All.Select(e => e.App).Distinct(StringComparer.Ordinal).ToArray();
        Apps = (settings.Apps.Length == 0 ? registered : settings.Apps).Distinct().Order(StringComparer.Ordinal).ToArray();
        // Apps controls scheduling only. An explicitly requested local command also needs a fresh check.
        var root = Path.Combine(connection.Directory, "discovery",
            CatalogVersion.Hash(new { connection.Server, connection.Plant, connection.User, connection.Mode }));
        slots = Apps.Union(registered).ToDictionary(a => a,
            a => new Slot(Path.Combine(root, CatalogVersion.Hash(a) + ".json")), StringComparer.Ordinal);
        foreach (var (app, slot) in slots)
        {
            slot.NeedsRestore = File.Exists(slot.Path);
            if (slot.NeedsRestore) Restore(app, slot);
        }
    }

    // A corrupt journal must not bring down other Apps or be silently overwritten by a new baseline.
    private bool Restore(string app, Slot slot)
    {
        try
        {
            if (File.Exists(slot.Path))
            {
                var history = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(slot.Path));
                if (history?.Latest?.Contracts == null || history.Changes == null ||
                    history.Latest.Contracts.Any(c => c?.Fields == null || c.Name == null || c.Version == null) ||
                    history.Changes.Any(c => c?.App != app)) throw new JsonException();
                slot.Current = new(null, history, null);
            }
            slot.NeedsRestore = false;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var failure = new OpcenterFailure(OpcenterErrorCategory.InvalidResponse, null,
                "Discovery journal unreadable.", "Check discovery files and permissions before refreshing again.");
            slot.Current = slot.Current with { Report = new(app, false, false, false, null, clock.GetUtcNow(),
                null, true, false, 0, [], failure) };
            return false;
        }
    }

    public IEnumerable<object> Status() => slots.Select(pair =>
    {
        var report = pair.Value.Current.Report;
        return new { app = pair.Key, scheduled = Apps.Contains(pair.Key), report?.Version, report?.LastSuccess,
            report?.CheckedAt, report?.Succeeded, report?.Stale, report?.HasOpenApi, report?.Failure };
    });

    public IEnumerable<(string App, RemoteContract Contract, bool Stale)> Remote()
    {
        foreach (var (app, slot) in slots)
        {
            var state = slot.Current;
            if (state.Snapshot == null) continue;
            foreach (var entry in state.Snapshot.Catalog.Contracts) yield return (app, entry, state.Report!.Stale);
        }
    }

    public IEnumerable<ContractChange> History(string? app)
    {
        if (app != null && !Tracks(app)) throw new ToolError("Unknown discovery App.");
        var since = clock.GetUtcNow().AddDays(-settings.ChangeHistoryDays);
        return slots.Where(p => app == null || p.Key == app).SelectMany(p => p.Value.Current.Journal.Changes)
            .Where(c => c.AtUtc >= since).OrderByDescending(c => c.AtUtc).ThenBy(c => c.App, StringComparer.Ordinal);
    }

    public async Task<RefreshBatch> Refresh(string[]? requested, string trigger, CancellationToken ct)
    {
        var names = requested?.Distinct(StringComparer.Ordinal).ToArray() ?? Apps;
        if (names.Length == 0 || names.Any(a => string.IsNullOrEmpty(a) || !Tracks(a)))
            throw new ToolError("Specify one or more configured or registered Apps.");
        var results = new RefreshReport[names.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, names.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (i, token) => results[i] = (await Update(names[i], trigger, token)).Report!);
        return new(results.All(r => r.Succeeded), results);
    }

    public async Task<(OpcenterMetadata Model, DateTimeOffset At, bool Cached, bool Stale)> Get(
        string app, bool refresh, int minutes, CancellationToken ct)
    {
        var current = slots[app].Current;
        if (!refresh && current.Snapshot != null && minutes > 0 &&
            clock.GetUtcNow() - current.Report!.LastSuccess < TimeSpan.FromMinutes(minutes))
            return (current.Snapshot.Model, current.Report.LastSuccess!.Value, true, current.Report.Stale);
        var state = await Update(app, "metadata", ct);
        if (state.Snapshot == null || refresh && !state.Report!.Succeeded) throw Failed(state.Report!);
        return (state.Snapshot.Model, state.Report!.LastSuccess!.Value, state.Report.Stale, state.Report.Stale);
    }

    public async Task<string> CommandVersion(Endpoint endpoint, bool force, CancellationToken ct)
    {
        var state = slots[endpoint.App].Current;
        if (force || state.Snapshot == null || state.Report!.Stale ||
            settings.RefreshOnContractMismatch && !state.Snapshot.Catalog.Contracts.Any(c => c.Kind == "command" && c.Name == endpoint.Name))
            state = await Update(endpoint.App, force ? "execute" : "preview", ct);
        if (!state.Report!.Succeeded || state.Snapshot == null) throw Failed(state.Report);
        var contract = state.Snapshot.Catalog.Contracts.SingleOrDefault(c => c.Kind == "command" && c.Name == endpoint.Name);
        if (contract == null || contract.Ambiguous)
            throw new ToolError("No unambiguous published command signature. Check deployment and preview again. Nothing sent.");
        return contract.Version;
    }

    private static ToolError Failed(RefreshReport report) =>
        new("Contract refresh failed. Check discovery status. No command sent.", report.Failure!.Category);

    private async Task<State> Update(string app, string trigger, CancellationToken ct)
    {
        var slot = slots[app];
        await slot.Gate.WaitAsync(ct);
        try
        {
            if (slot.NeedsRestore && !Restore(app, slot)) return slot.Current;
            var before = slot.Current;
            var previous = before.Journal.Latest;
            try
            {
                var (model, files) = await transport.Read(app, before.Snapshot?.Files, trigger == "timer", ct);
                if (previous?.HasOpenApi == true && files.Api == null && settings.LoadOpenApi)
                    throw new InvalidDataException("Missing previously available OpenAPI.");
                var version = before.Snapshot != null && files.SameContent(before.Snapshot.Files)
                    ? before.Snapshot.Catalog : CatalogVersion.Create(model, files.Api?.Data);
                var now = clock.GetUtcNow();
                var changes = Diff(app, trigger, previous, version, now);
                var retained = before.Journal.Changes.Where(c => c.AtUtc >= now.AddDays(-settings.ChangeHistoryDays))
                    .Concat(changes).ToArray();
                var journal = new Journal(version, retained);
                ct.ThrowIfCancellationRequested();
                if (previous?.Version != version.Version || previous.HasOpenApi != version.HasOpenApi ||
                    retained.Length != before.Journal.Changes.Length)
                    Save(slot.Path, journal);
                var report = new RefreshReport(app, true, previous == null, changes.Length > 0, version.Version, now,
                    now, false, version.HasOpenApi, changes.Length, changes.Take(20).ToArray(), null);
                return slot.Current = new(new(model, files, version), journal, report);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                var failure = OpcenterFailure.FromException(ex, readOnly: true);
                var report = new RefreshReport(app, false, false, false, previous?.Version, clock.GetUtcNow(),
                    before.Report?.LastSuccess, true, previous?.HasOpenApi == true, 0, [], failure);
                return slot.Current = new(settings.KeepLastValidSnapshot ? before.Snapshot : null, before.Journal, report);
            }
        }
        finally { slot.Gate.Release(); }
    }

    private static ContractChange[] Diff(string app, string trigger, CatalogVersion? old, CatalogVersion current, DateTimeOffset at)
    {
        if (old == null || old.Version == current.Version) return [];
        var left = old.Contracts.ToDictionary(c => (c.Kind, c.Name));
        var right = current.Contracts.ToDictionary(c => (c.Kind, c.Name));
        var changes = new List<ContractChange>();
        foreach (var key in left.Keys.Union(right.Keys))
        {
            var a = left.GetValueOrDefault(key);
            var b = right.GetValueOrDefault(key);
            if (a?.Version == b?.Version) continue;
            var fields = a == null || b == null ? [] : a.Fields.Keys.Union(b.Fields.Keys)
                .Where(k => a.Fields.GetValueOrDefault(k) != b.Fields.GetValueOrDefault(k))
                .Select(k => (a.Fields.ContainsKey(k) ? b.Fields.ContainsKey(k) ? "~" : "-" : "+") + k).ToArray();
            changes.Add(new(app, at, trigger, key.Kind, key.Name, a == null ? "added" : b == null ? "removed" : "modified",
                a?.Version, b?.Version, fields));
        }
        return changes.ToArray();
    }

    private static void Save(string path, Journal journal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(journal));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed class DiscoveryWorker(CatalogDiscovery discovery, DiscoverySettings settings,
    ILogger<DiscoveryWorker> logger, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (settings.RefreshOnStartup) await Run("startup");
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(settings.RefreshIntervalMinutes), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken)) await Run("timer");

        async Task Run(string trigger)
        {
            if (discovery.Apps.Length == 0) return;
            var batch = await discovery.Refresh(null, trigger, stoppingToken);
            foreach (var r in batch.Apps.Where(r => !r.Succeeded || r.Changed || r.Baseline))
                logger.Log(r.Succeeded ? LogLevel.Information : LogLevel.Warning,
                    "Discovery {Trigger} {App}: baseline={Baseline}, changes={Count}, failure={Category}",
                    trigger, r.App, r.Baseline, r.ChangeCount, r.Failure?.Category);
        }
    }
}
