using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Factory.Demo;
using Factory.WebApi.Model.Opcenter;
using Microsoft.Extensions.Logging.Abstractions;
using Opcenter.Sdk;
using Xunit;

namespace Opcenter.Mcp.Tests;

public sealed partial class OpcenterTests
{
    private sealed class Deployment : HttpMessageHandler
    {
        public string Metadata = DemoOpcenterHandler.Metadata;
        public string OpenApi = DemoOpcenterHandler.OpenApi;
        public HttpStatusCode ApiStatus = HttpStatusCode.OK;
        public int Conditional;
        public int Gets;
        public int Writes;
        public bool Unchanged;
        public bool RequireAuth;
        public int Tokens;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Token"))
            {
                Tokens++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"access_token\":\"demo-token\"}") });
            }
            if (RequireAuth) Assert.Equal("Bearer demo-token", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Post)
            {
                Writes++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("""{"Succeeded":true}""") });
            }
            Interlocked.Increment(ref Gets);
            var api = path.EndsWith("$openapi");
            if (path.Contains("/Broken/")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (api && ApiStatus != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(ApiStatus));
            if (request.Headers.IfNoneMatch.Count != 0)
            {
                Conditional++;
                if (Unchanged) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(api ? (path.Contains("/Other/") ? OpenApi.Replace("/Factory/", "/Other/") : OpenApi) : Metadata) };
            result.Headers.ETag = new EntityTagHeaderValue("\"version-1\"");
            return Task.FromResult(result);
        }
    }

    private static readonly Catalog FactoryCatalog = new([typeof(FindOrders).Assembly]);

    private sealed class ControlledClock : TimeProvider
    {
        internal readonly TaskCompletionSource<Action> Tick = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan Period { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Period = period;
            Tick.SetResult(() => callback(state));
            return new Timer(callback, state, Timeout.Infinite, Timeout.Infinite);
        }
    }

    private HttpClient Setup(Deployment server, out CatalogDiscovery discovery, DiscoverySettings? settings = null,
        TimeProvider? clock = null)
    {
        settings ??= new();
        if (settings.Apps.Length == 0 && settings.LoadMode == null) settings = settings with { Apps = ["Factory"] };
        var handler = new DiscoveryTransport(server, settings);
        var http = new HttpClient(handler);
        OpcenterSdk.Configure(connection.Server, connection.Plant, http, server.RequireAuth ? "mock" : null,
            server.RequireAuth ? "mock" : null);
        discovery = new(settings, connection, FactoryCatalog, handler, clock);
        return http;
    }

    [Fact]
    public async Task ManualAndDeploymentRefreshShareHistoryAndReplaceRemoteEntries()
    {
        var server = new Deployment();
        using var http = Setup(server, out var discovery);
        var tools = new Tools(FactoryCatalog, connection, discovery: discovery);
        Assert.True((await tools.RefreshCatalog()).IsError);
        Assert.True((await tools.RefreshCatalog("Factory", all: true)).IsError);
        Assert.True((await tools.RefreshCatalog("not-registered")).IsError);
        Assert.Equal(0, server.Gets);
        var first = Data(await tools.RefreshCatalog(all: true)).GetProperty("apps")[0];
        Assert.True(first.GetProperty("baseline").GetBoolean());
        Assert.True(first.GetProperty("hasOpenApi").GetBoolean());
        Assert.Empty(discovery.History(null));
        server.Metadata = server.Metadata.Replace("MaxLength='64'", "MaxLength='128'")
            .Replace("FindOrders", "FindOrdersV2")
            .Replace("</EntityContainer>", "<EntitySet Name='ExtraOrders' EntityType='Factory.FactoryOrder'/></EntityContainer>");
        server.OpenApi = server.OpenApi.Replace("FindOrders", "FindOrdersV2");
        var batch = await discovery.Refresh(["Factory"], "deployment", default);
        Assert.True(batch.Succeeded);
        var changes = Assert.Single(batch.Apps).Changes;
        Assert.Contains(changes, c => c.Name == "Orders" && c.Fields.Contains("~NId"));
        Assert.Contains(changes, c => c.Name == "ExtraOrders" && c.Change == "added");
        Assert.Contains(changes, c => c.Name == "FindOrders" && c.Change == "removed");
        Assert.Contains(changes, c => c.Name == "FindOrdersV2" && c.Change == "added");
        Assert.Equal(2, Data(await tools.Changes("Factory", "function")).GetProperty("total").GetInt32());
        Assert.True(Data(await tools.Describe("entity", "Factory.ExtraOrders")).GetProperty("enabled").GetBoolean());
        Assert.Equal(1, Data(await tools.Search("ExtraOrders")).GetProperty("total").GetInt32());
        Assert.Equal(1, Data(await tools.Search("ExtraOrders", enabledOnly: true)).GetProperty("total").GetInt32());
        Assert.Equal(128, Data(await tools.Metadata("Factory", "Orders", fields: ["NId"]))
            .GetProperty("properties")[0].GetProperty("maxLength").GetInt32());
        Assert.Equal(4, server.Gets);
        Assert.False(Data(await tools.RefreshCatalog("Factory")).GetProperty("apps")[0].GetProperty("changed").GetBoolean());
        Assert.Equal(changes.Length, discovery.History(null).Count());
    }

    [Fact]
    public async Task JournalSurvivesRestartAndPrunesOldChanges()
    {
        var clock = new TestClock();
        var server = new Deployment();
        using var http = Setup(server, out var first, clock: clock);
        await first.Refresh(null, "startup", default);
        server.Metadata = server.Metadata.Replace("MaxLength='64'", "MaxLength='72'");
        await first.Refresh(null, "manual", default);
        using var again = Setup(server, out var second, clock: clock);
        Assert.Single(second.History("Factory"));
        server.Metadata = DemoOpcenterHandler.Metadata;
        Assert.True((await second.Refresh(null, "startup", default)).Apps[0].Changed);
        Assert.Equal(2, second.History(null).Count());
        clock.Now = clock.Now.AddDays(31);
        await second.Refresh(null, "timer", default);
        Assert.Empty(second.History(null));
        using var third = Setup(server, out var last, clock: clock);
        Assert.Empty(last.History(null));
    }

    [Fact]
    public async Task CorruptJournalIsIsolatedAndRetriedAfterRepair()
    {
        var server = new Deployment();
        using var http = Setup(server, out var initial);
        Assert.True((await initial.Refresh(null, "startup", default)).Succeeded);
        var file = Assert.Single(Directory.GetFiles(connection.Directory, "*.json", SearchOption.AllDirectories));
        var good = File.ReadAllBytes(file);
        File.WriteAllText(file, "{bad");
        using var again = Setup(server, out var restarted, new() { Apps = ["Factory", "Other"] });
        var report = await restarted.Refresh(null, "startup", default);
        Assert.False(report.Apps.Single(r => r.App == "Factory").Succeeded);
        Assert.True(report.Apps.Single(r => r.App == "Other").Succeeded);
        Assert.Equal("{bad", File.ReadAllText(file));
        File.WriteAllBytes(file, good);
        Assert.True((await restarted.Refresh(["Factory"], "manual", default)).Succeeded);
    }

    [Fact]
    public async Task FailedRefreshKeepsPriorSnapshotAndIsolatesApps()
    {
        var server = new Deployment();
        using var http = Setup(server, out var discovery, new() { Apps = ["Factory", "Broken"] });
        var initial = await discovery.Refresh(null, "startup", default);
        Assert.False(initial.Succeeded);
        Assert.True(initial.Apps.Single(a => a.App == "Factory").Succeeded);
        var tools = new Tools(FactoryCatalog, connection, discovery: discovery);
        server.Metadata = server.Metadata.Replace("Name='Orders'", "Name='Pending'");
        server.OpenApi = "<html>private-data</html>";
        var failed = await tools.RefreshCatalog("Factory");
        Assert.True(failed.IsError);
        Assert.DoesNotContain("private-data", failed.StructuredContent.ToString());
        var page = Data(await tools.Metadata("Factory", "Orders"));
        Assert.True(page.GetProperty("stale").GetBoolean());
        Assert.Empty(discovery.History(null));
        server.ApiStatus = HttpStatusCode.NotFound;
        Assert.False((await discovery.Refresh(["Factory"], "manual", default)).Succeeded);
        server.ApiStatus = HttpStatusCode.OK;
        server.OpenApi = DemoOpcenterHandler.OpenApi;
        Assert.True((await discovery.Refresh(["Factory"], "manual", default)).Succeeded);
        Assert.False(Data(await tools.Metadata("Factory", "Pending")).GetProperty("stale").GetBoolean());
    }

    [Fact]
    public async Task PollUsesValidatorsAndManualRefreshBypassesThemWithSdkAuthentication()
    {
        var server = new Deployment { RequireAuth = true };
        using var http = Setup(server, out var discovery);
        Assert.True((await discovery.Refresh(null, "startup", default)).Succeeded);
        server.Unchanged = true;
        var tick = (await discovery.Refresh(null, "timer", default)).Apps[0];
        Assert.True(tick.Succeeded);
        Assert.False(tick.Changed);
        Assert.Equal(2, server.Conditional);
        await discovery.Refresh(null, "manual", default);
        Assert.Equal(2, server.Conditional);
        Assert.Equal(6, server.Gets);
        Assert.Equal(1, server.Tokens);
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("deleted")]
    [InlineData("api")]
    [InlineData("outage")]
    public async Task ChangedOrUnverifiableCommandDuringApprovalCannotBeSent(string reason)
    {
        var server = new Deployment();
        using var http = Setup(server, out var discovery);
        var gate = new CommandGate(connection, discovery);
        var endpoint = FactoryCatalog.Get("command", "Factory.ConfirmOrder");
        var preview = await gate.PrepareAsync(endpoint, Json(new { Order = new { NId = "WO" } }),
            Guid.NewGuid(), "WO", "test", default);
        Assert.NotNull(preview.ContractVersion);
        Task<bool> Approve(Preview _, CancellationToken ct)
        {
            switch (reason)
            {
                case "nested": server.Metadata = server.Metadata.Replace("Name='OrderReference'>",
                    "Name='OrderReference'><Property Name='NewField' Type='Edm.String'/>"); break;
                case "deleted": server.Metadata = server.Metadata.Replace("ConfirmOrder", "ConfirmOrderV2");
                    server.OpenApi = server.OpenApi.Replace("ConfirmOrder", "ConfirmOrderV2"); break;
                case "api": server.OpenApi = server.OpenApi.Replace("64", "80"); break;
                case "outage": server.ApiStatus = HttpStatusCode.ServiceUnavailable; break;
            }
            return Task.FromResult(true);
        }
        await Assert.ThrowsAsync<ToolError>(() => gate.Execute(preview.PreviewId, Approve, default));
        Assert.Equal(0, server.Writes);
        Assert.Empty(Directory.GetFiles(connection.Directory, "*.request.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UnrelatedChangeDoesNotInvalidateCommandAndReceiptsStillReplay()
    {
        var server = new Deployment();
        using var http = Setup(server, out var discovery);
        var gate = new CommandGate(connection, discovery);
        var requestId = Guid.NewGuid();
        Task<Preview> Preview() => gate.PrepareAsync(FactoryCatalog.Get("command", "Factory.ConfirmOrder"),
            Json(new { Order = new { NId = "WO" } }), requestId, "WO", "test", default);
        var preview = await Preview();
        server.Metadata = server.Metadata.Replace("MaxLength='64'", "MaxLength='72'");
        Assert.Equal("succeeded", (await gate.Execute(preview.PreviewId, Accept, default)).Outcome);
        var replay = await Preview();
        Assert.Equal("succeeded", (await gate.Execute(replay.PreviewId, (_, _) => throw new Exception(), default)).Outcome);
        Assert.Equal(1, server.Writes);
    }

    [Fact]
    public async Task TimerChecksForChangesWithoutStartupOrOverlappingPolls()
    {
        var clock = new ControlledClock();
        var settings = new DiscoverySettings { RefreshOnStartup = false, RefreshIntervalMinutes = 7 };
        var server = new Deployment();
        using var http = Setup(server, out var discovery, settings);
        using var worker = new DiscoveryWorker(discovery, settings, NullLogger<DiscoveryWorker>.Instance, clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        var tick = await clock.Tick.Task.WaitAsync(timeout.Token);
        Assert.Equal(TimeSpan.FromMinutes(7), clock.Period);
        Assert.Equal(0, server.Gets);
        tick();
        while (!discovery.Remote().Any()) await Task.Delay(10, timeout.Token);
        server.Metadata = server.Metadata.Replace("MaxLength='64'", "MaxLength='42'");
        tick();
        while (!discovery.History(null).Any()) await Task.Delay(10, timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal("timer", Assert.Single(discovery.History(null)).Trigger);
        Assert.Equal(4, server.Gets);
    }

    [Fact]
    public async Task UnknownCachedFieldRefreshesOnlyOnce()
    {
        var server = new Deployment();
        using var http = Setup(server, out var discovery);
        var tools = new Tools(FactoryCatalog, connection, discovery: discovery);
        Data(await tools.Metadata("Factory", "Orders"));
        server.Metadata = server.Metadata.Replace("Name='IsConfirmed'", "Name='Updated'");
        var page = Data(await tools.Metadata("Factory", "Orders", fields: ["Updated"]));
        Assert.False(page.GetProperty("cached").GetBoolean());
        Assert.Equal(4, server.Gets);
        Assert.True((await tools.Metadata("Factory", "Orders", fields: ["absent"])).IsError);
        Assert.Equal(6, server.Gets);
    }

    [Fact]
    public async Task MissingRequiredApiAndStaleCommandNeverUseLastSuccessfulVersion()
    {
        var server = new Deployment { ApiStatus = HttpStatusCode.NotFound };
        using var http = Setup(server, out var discovery, new() { RequireOpenApi = true });
        Assert.False((await discovery.Refresh(null, "startup", default)).Succeeded);
        Assert.Empty(discovery.Remote());
        server.ApiStatus = HttpStatusCode.OK;
        Assert.True((await discovery.Refresh(null, "manual", default)).Succeeded);
        server.Metadata = "<bad";
        Assert.False((await discovery.Refresh(null, "timer", default)).Succeeded);
        var tools = new Tools(FactoryCatalog, connection, discovery: discovery);
        var result = await tools.PreviewCommand("Factory.ConfirmOrder",
            new System.Text.Json.Nodes.JsonObject { ["Order"] = new System.Text.Json.Nodes.JsonObject { ["NId"] = "WO" } },
            Guid.NewGuid(), "WO", "test");
        Assert.True(result.IsError);
        Assert.Equal(0, server.Writes);
    }

    [Fact]
    public async Task WorkerRefreshesOnStartupAndOfflineToolsNeverConnect()
    {
        var server = new Deployment();
        using var http = Setup(server, out var discovery);
        var offline = new Tools(FactoryCatalog, connection with { Server = "" });
        Assert.True((await offline.RefreshCatalog(all: true)).IsError);
        Assert.Equal(0, server.Gets);
        using var worker = new DiscoveryWorker(discovery, new(), NullLogger<DiscoveryWorker>.Instance, TimeProvider.System);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        while (!discovery.Remote().Any()) await Task.Delay(20, timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(2, server.Gets);
    }
}
