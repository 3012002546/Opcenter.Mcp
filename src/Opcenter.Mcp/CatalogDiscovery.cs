using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed record DiscoverySettings
{
    public bool Enabled { get; init; } = true;
    public bool RefreshOnStartup { get; init; } = true;
    public int RefreshIntervalMinutes { get; init; } = 5;
    public bool RefreshOnContractMismatch { get; init; } = true;
    public bool KeepLastValidSnapshot { get; init; } = true;
    public int ChangeHistoryDays { get; init; } = 30;
    public string[] Apps { get; init; } = [];
    public bool LoadOpenApi { get; init; } = true;
    public bool RequireOpenApi { get; init; }
    public string OpenApiPath { get; init; } = "odata/$openapi";

    public AppLoadMode? LoadMode { get; init; }
    public AppLoadMode Mode => LoadMode ?? (Apps.Length == 0 ? AppLoadMode.All : AppLoadMode.Specified);
    public static bool ValidApp(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 256 &&
        name is not ("." or "..") && Uri.EscapeDataString(name) == name;

    public void Validate()
    {
        if (RefreshIntervalMinutes is < 1 or > 1440 || ChangeHistoryDays is < 1 or > 3650 ||
            !Enum.IsDefined(Mode) || Mode == AppLoadMode.Specified && Apps.Length == 0 ||
            OpenApiPath is not ("odata/$openapi" or "$openapi") || RequireOpenApi && !LoadOpenApi ||
            Apps.Any(a => !ValidApp(a)))
            throw new InvalidOperationException("Invalid Discovery settings. Check Apps, LoadMode, refresh interval and retention.");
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
    // Keep SDK versions only. Older journals establish a new baseline without losing their history.
    private sealed record Entry(string Kind, string Name, string Version);
    private sealed record Baseline(string Version, Entry[] Contracts, bool HasOpenApi, int Format = 0);
    private sealed record Journal(Baseline? Latest, ContractChange[] Changes);
    private sealed record State(OpcenterAppCatalog? Snapshot, Journal Journal, RefreshReport? Report);
    private sealed class Slot(string path)
    {
        public readonly string Path = path;
        public bool NeedsRestore;
        public volatile State Current = new(null, new(null, []), null);
    }

    private readonly DiscoverySettings settings;
    private readonly DiscoveryTransport transport;
    private readonly TimeProvider clock;
    private readonly string root;
    private readonly int cacheMinutes;
    private readonly ConcurrentDictionary<string, Slot> slots = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim publishing = new(1, 1);
    private volatile string[] scheduled;
    public string[] Apps => scheduled;
    public string LoadMode => settings.Mode.ToString();
    public bool RefreshOnContractMismatch => settings.RefreshOnContractMismatch;
    public bool Tracks(string app) => slots.ContainsKey(app);
    public bool CanLoad(string app) => DiscoverySettings.ValidApp(app) &&
        (settings.Mode != AppLoadMode.Specified || Apps.Contains(app));
    public bool Loaded(string app) => slots.TryGetValue(app, out var s) && s.Current.Snapshot != null;
    public static string Kind(ContractKind kind) => kind == ContractKind.ReadingFunction ? "function" :
        kind == ContractKind.Command ? "command" : "entity";
    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public CatalogDiscovery(DiscoverySettings settings, Connection connection, Catalog catalog,
        DiscoveryTransport transport, TimeProvider? clock = null, int cacheMinutes = 30)
    {
        settings.Validate();
        this.settings = settings;
        this.transport = transport;
        this.clock = clock ?? TimeProvider.System;
        this.cacheMinutes = cacheMinutes;
        root = Path.Combine(connection.Directory, "discovery",
            Hash(new { connection.Server, connection.Plant, connection.User, connection.Mode }));
        scheduled = settings.Mode == AppLoadMode.OnDemand ? [] : settings.Apps.Distinct().ToArray();
        foreach (var app in scheduled.Concat(catalog.All.Select(e => e.App)).Distinct())
            if (CanLoad(app)) SlotFor(app);
    }

    private Slot SlotFor(string app) => slots.GetOrAdd(app, key =>
    {
        var slot = new Slot(Path.Combine(root, Hash(key) + ".json"));
        slot.NeedsRestore = File.Exists(slot.Path);
        if (slot.NeedsRestore) Restore(key, slot);
        return slot;
    });

    // A corrupt journal must not bring down other Apps or be silently overwritten by a new baseline.
    private bool Restore(string app, Slot slot)
    {
        try
        {
            if (File.Exists(slot.Path))
            {
                var history = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(slot.Path));
                if (history?.Latest?.Contracts == null || history.Changes == null ||
                    history.Latest.Contracts.Any(c => c == null || c.Name == null || c.Version == null) ||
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

    public IEnumerable<object> Status() => slots.Where(pair => pair.Value.Current.Report != null || Apps.Contains(pair.Key)).Select(pair =>
    {
        var report = pair.Value.Current.Report;
        return new { app = pair.Key, scheduled = Apps.Contains(pair.Key), report?.Version, report?.LastSuccess,
            report?.CheckedAt, report?.Succeeded, report?.Stale, report?.HasOpenApi, report?.Failure };
    });

    public IEnumerable<Published> Remote()
    {
        foreach (var slot in slots.Values)
        {
            var state = slot.Current;
            if (state.Snapshot is not { } current) continue;
            foreach (var c in current.Contracts)
                yield return new(c, current.Metadata!, state.Report!.Stale, state.Report.HasOpenApi);
        }
    }

    public async Task<Published?> Find(string kind, string target, bool force, CancellationToken ct)
    {
        var parts = target.Split('.', 2);
        if (parts.Length != 2 || !CanLoad(parts[0])) return null;
        var app = parts[0];
        var state = SlotFor(app).Current;
        if (force || state.Snapshot == null || state.Report!.Stale ||
            clock.GetUtcNow() - state.Report.LastSuccess >= TimeSpan.FromMinutes(cacheMinutes))
        {
            await Refresh([app], "lookup", ct);
            state = slots[app].Current;
        }
        if (state.Report?.Succeeded != true) throw Failed(state.Report!);
        var entry = state.Snapshot!.Contracts.FirstOrDefault(c => Kind(c.Kind) == kind && c.Name == parts[1]);
        return entry == null ? null : new Published(entry, state.Snapshot.Metadata!, false, state.Report.HasOpenApi);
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
        if (requested is { Length: 0 } || requested?.Any(a => !CanLoad(a)) == true)
            throw new ToolError("Specify valid App names within the configured scope.");
        await publishing.WaitAsync(ct);
        try
        {
            var result = new List<RefreshReport>();
            var all = requested == null && settings.Mode == AppLoadMode.All && settings.LoadOpenApi;
            var previous = OpcenterSdk.Catalog;
            var reports = new List<OpcenterCatalog>();
            var failures = new List<DiscoveryIssue>();
            if (all)
            {
                var report = await transport.Poll(trigger == "timer", () => OpcenterSdk.RefreshAsync(ct));
                reports.Add(report);
                failures.AddRange(report.Issues.Where(i => i.App == null));
                if (failures.Count != 0)
                {
                    foreach (var app in Apps)
                        result.Add(Fail(app, SlotFor(app), failures[0].Failure));
                    result.Add(new("$openapi", false, false, false, null, clock.GetUtcNow(), null, true,
                        false, 0, [], failures[0].Failure));
                    return new(false, result.ToArray());
                }
                // An App without commands may be missing from the solution document.
                scheduled = report.Apps.Keys.Concat(settings.Apps).Concat(slots.Keys.Where(Loaded))
                    .Distinct().Order(StringComparer.Ordinal).ToArray();
            }

            var targets = requested ?? (settings.Mode == AppLoadMode.OnDemand ? slots.Keys.Where(Loaded).ToArray()
                : settings.Mode == AppLoadMode.All && !settings.LoadOpenApi ? slots.Keys.ToArray() : Apps);
            var extra = targets.Distinct().Except(reports.SelectMany(r => r.Apps.Keys)).ToArray();
            var refreshed = new OpcenterCatalog[extra.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, extra.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (i, token) => refreshed[i] = await transport.Poll(trigger == "timer",
                    () => OpcenterSdk.RefreshAsync(extra[i], token)));
            reports.AddRange(refreshed);

            var current = OpcenterSdk.Catalog;
            var changes = previous.Compare(current).ToLookup(d => (d.App, Kind(d.Kind), d.Name));
            foreach (var app in reports.SelectMany(r => r.Apps.Values))
                result.Add(Publish(app, trigger, changes, ct));
            if (settings.Mode == AppLoadMode.OnDemand)
                scheduled = slots.Keys.Where(Loaded).Order(StringComparer.Ordinal).ToArray();
            return new(result.All(r => r.Succeeded), result.ToArray());
        }
        finally { publishing.Release(); }
    }

    private RefreshReport Publish(OpcenterAppCatalog incoming, string trigger,
        ILookup<(string, string, string), ContractDifference> differences, CancellationToken ct)
    {
        var app = incoming.App;
        var slot = SlotFor(app);
        if (slot.NeedsRestore && !Restore(app, slot)) return slot.Current.Report!;
        var before = slot.Current;
        var previous = before.Journal.Latest;
        var hasApi = !incoming.Issues.Any(i => i.Source == "$openapi");
        var failure = incoming.Issues.FirstOrDefault(i => i.Source != "$openapi" ||
            settings.RequireOpenApi || previous?.HasOpenApi == true && settings.LoadOpenApi ||
            settings.LoadOpenApi && i.Failure.HttpStatusCode is not (404 or 405 or 501));
        if (failure != null) return Fail(app, slot, failure.Failure);
        try
        {
            var now = clock.GetUtcNow();
            var version = new Baseline(incoming.AppVersion,
                incoming.Contracts.Select(c => new Entry(Kind(c.Kind), c.Name, c.ContractVersion)).ToArray(), hasApi, 1);
            var baseline = previous is not { Format: 1 };
            var changes = new List<ContractChange>();
            if (!baseline && previous!.Version != version.Version)
            {
                var left = previous.Contracts.ToDictionary(c => (c.Kind, c.Name));
                var right = version.Contracts.ToDictionary(c => (c.Kind, c.Name));
                foreach (var key in left.Keys.Union(right.Keys))
                {
                    var a = left.GetValueOrDefault(key);
                    var b = right.GetValueOrDefault(key);
                    if (a?.Version == b?.Version) continue;
                    var paths = differences[(app, key.Kind, key.Name)].Select(d =>
                    {
                        var prefix = d.Before == null ? "+" : d.After == null ? "-" : "~";
                        var type = incoming.Contracts.FirstOrDefault(c => c.Name == key.Name && Kind(c.Kind) == key.Kind)?.Model?.Name;
                        return prefix + (type != null && d.Path.StartsWith(type + ".", StringComparison.Ordinal)
                            ? d.Path[(type.Length + 1)..] : d.Path);
                    }).Take(64).ToArray();
                    changes.Add(new(app, now, trigger, key.Kind, key.Name, a == null ? "added" : b == null ? "removed" :
                        "modified", a?.Version, b?.Version, paths));
                }
            }
            var retained = before.Journal.Changes.Where(c => c.AtUtc >= now.AddDays(-settings.ChangeHistoryDays))
                .Concat(changes).ToArray();
            var journal = new Journal(version, retained);
            ct.ThrowIfCancellationRequested();
            if (baseline || previous!.Version != version.Version || previous.HasOpenApi != hasApi ||
                retained.Length != before.Journal.Changes.Length) Save(slot.Path, journal);
            var report = new RefreshReport(app, true, baseline, changes.Count > 0, version.Version, now, now,
                false, hasApi, changes.Count, changes.Take(20).ToArray(), null);
            slot.Current = new(incoming, journal, report);
            return report;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Fail(app, slot, OpcenterFailure.FromException(ex, readOnly: true));
        }
    }

    private RefreshReport Fail(string app, Slot slot, OpcenterFailure failure)
    {
        var before = slot.Current;
        var last = before.Journal.Latest;
        var report = new RefreshReport(app, false, false, false, last?.Version, clock.GetUtcNow(),
            before.Report?.LastSuccess, true, last?.HasOpenApi == true, 0, [], failure);
        slot.Current = new(settings.KeepLastValidSnapshot ? before.Snapshot : null, before.Journal, report);
        return report;
    }

    public async Task<(OpcenterMetadata Model, DateTimeOffset At, bool Cached, bool Stale)> Get(
        string app, bool refresh, int minutes, CancellationToken ct)
    {
        if (!CanLoad(app)) throw new ToolError("App outside discovery scope.");
        var current = SlotFor(app).Current;
        if (!refresh && current.Snapshot != null && minutes > 0 &&
            clock.GetUtcNow() - current.Report!.LastSuccess < TimeSpan.FromMinutes(minutes))
            return (current.Snapshot.Metadata!, current.Report.LastSuccess!.Value, true, current.Report.Stale);
        await Refresh([app], "metadata", ct);
        var state = slots[app].Current;
        if (state.Snapshot == null || refresh && !state.Report!.Succeeded) throw Failed(state.Report!);
        return (state.Snapshot.Metadata!, state.Report!.LastSuccess!.Value, state.Report.Stale, state.Report.Stale);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    // Hold off scheduled refreshes between final verification and the SDK resolving this exact command.
    public async Task<IDisposable> VerifyCommand(string app, string name, string expected, CancellationToken ct)
    {
        await publishing.WaitAsync(ct);
        try
        {
            var before = OpcenterSdk.Catalog;
            var check = await OpcenterSdk.CheckContractAsync(app, name, expected, cancellationToken: ct);
            var current = OpcenterSdk.Catalog;
            if (current.Apps.TryGetValue(app, out var snapshot))
            {
                if (check.Status == ContractStatus.Unverifiable)
                    throw new ToolError("Command contract unverifiable. Nothing sent.");
                var changes = before.Compare(current).ToLookup(d => (d.App, Kind(d.Kind), d.Name));
                var report = Publish(snapshot, "verification", changes, ct);
                if (!report.Succeeded) throw Failed(report);
            }
            if (check.Status != ContractStatus.Unchanged || snapshot == null)
                throw new ToolError($"Command contract {check.Status}. Review the declaration and preview again. Nothing sent.");
            return new Lease(publishing);
        }
        catch
        {
            publishing.Release();
            throw;
        }
    }

    private static ToolError Failed(RefreshReport report) =>
        new("Contract refresh failed. Check discovery status. No command sent.", report.Failure!.Category);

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
            if (settings.Mode == AppLoadMode.OnDemand && discovery.Apps.Length == 0) return;
            RefreshBatch batch;
            try { batch = await discovery.Refresh(null, trigger, stoppingToken); }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Discovery {Trigger} failed ({Error}). Retrying at the next interval.", trigger, e.GetType().Name);
                return;
            }
            foreach (var r in batch.Apps.Where(r => !r.Succeeded || r.Changed || r.Baseline))
                logger.Log(r.Succeeded ? LogLevel.Information : LogLevel.Warning,
                    "Discovery {Trigger} {App}: baseline={Baseline}, changes={Count}, failure={Category}",
                    trigger, r.App, r.Baseline, r.ChangeCount, r.Failure?.Category);
        }
    }
}
