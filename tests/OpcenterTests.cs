using System.Net;
using System.Text.Json;
using System.IO.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Factory.Demo;
using Factory.WebApi.Model.Opcenter;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Opcenter.Sdk;
using Xunit;
using Xunit.Abstractions;

namespace Opcenter.Mcp.Tests;

[OpcenterApp("Other")]
public sealed class WorkCell : Entity<WorkCell> { }

public sealed partial class OpcenterTests(ITestOutputHelper log) : IDisposable
{
    private const string Entity = "Configuration.ConfigurationAppDomain";
    private const string Function = "Configuration.GetConfigurationKeyList";
    private const string Command = "Configuration.AddConfigurationAppDomain";
    private static readonly Catalog Catalog = new([typeof(OpcenterSdk).Assembly]);
    private readonly Connection connection = new("https://op.invalid", "Plant", "tester",
        Path.Combine(Path.GetTempPath(), "opcenter-test-" + Guid.NewGuid().ToString("N")));

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    public void Dispose()
    {
        if (Directory.Exists(connection.Directory)) Directory.Delete(connection.Directory, recursive: true);
    }

    [Fact]
    public void EveryContractCanBeDescribed()
    {
        var failures = new List<string>();
        foreach (var group in Catalog.All.GroupBy(x => x.Kind))
        {
            log.WriteLine($"{group.Key} {group.Count()}");
            foreach (var e in group)
            {
                try
                {
                    if (e.Input != null) Json(Contract.Describe(e.Input, true));
                    Json(Contract.Describe(e.Output, false));
                }
                catch (Exception ex) { failures.Add($"{e.Target} {ex.Message}"); }
            }
        }
        Assert.Empty(failures);
        Assert.Equal("Material.MaterialLot", Catalog.Get("entity", "Material.MaterialLot").Target);
        Assert.NotNull(Catalog.Get("command", "Configuration.AddConfigurationMultiValue"));
    }

    [Fact]
    public async Task SearchAndDescribeIncludeSdkDocumentation()
    {
        var tools = new Tools(Catalog, connection);
        var matches = await tools.Search("Adds a configuration domain", kind: "command");
        Assert.Contains(Command, matches.StructuredContent.ToString());
        var description = await tools.Describe("command", Command);
        Assert.Contains("Maximum length is 255", description.StructuredContent.ToString());
        foreach (var e in Catalog.All)
        {
            var result = await tools.Describe(e.Kind, e.Target, comments: false);
            Assert.False(result.IsError, e.Target);
        }
    }

    [Fact]
    public async Task OfflineUnknownAndMalformedReadsNeverReachHttp()
    {
        using var http = Connect(_ => throw new Exception(), out var handler);
        var tools = new Tools(Catalog, connection);
        var offline = new Tools(Catalog, connection with { Server = "" });
        Assert.True((await offline.Query(Entity, new(["NId"]), default)).IsError);
        Assert.True((await offline.Function(Function, new(), new(["NId"]), default)).IsError);
        var search = await offline.Search(enabledOnly: true);
        Assert.Equal(0, search.StructuredContent!.Value.GetProperty("total").GetInt32());
        Assert.True((await tools.Query("Unknown.Entity", new(["Id"]), default)).IsError);
        Assert.True((await tools.Query(Entity, new(["Id"], Top: 101), default)).IsError);
        Assert.True((await tools.Query(Entity, new(["Id"], OrderBy: "Id &$expand=bad"), default)).IsError);
        Assert.True((await tools.Query(Entity, new(["NoSuchField"]), default)).IsError);
        Assert.True((await tools.Function(Function, new(), new(["NId"]), default)).IsError);
        Assert.True((await tools.Function(Function, new() { ["ConfigurationAppDomain_Id"] = "bad" }, new(["NId"]), default)).IsError);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task QueryEncodesFilterAndLimitsProjectionAndRows()
    {
        using var http = Connect(_ => """{"value":[{"NId":"first","Secret":"hidden"},{"NId":"second"}],"@odata.count":"13","@odata.nextLink":"hidden"}""", out var handler);
        var result = await new Tools(Catalog, connection).Query(Entity,
            new(["NId"], "NId eq 'A&B'&$expand=unsafe", "NId desc", 1, 2, true), default);
        Assert.False(result.IsError);
        var json = result.StructuredContent!.Value;
        Assert.Equal(13, json.GetProperty("count").GetInt32());
        Assert.Equal(1, json.GetProperty("returned").GetInt32());
        Assert.DoesNotContain("hidden", json.GetRawText());
        Assert.DoesNotContain("second", json.GetRawText());
        Assert.Contains("/sit-svc/Plant/Application/Configuration/odata/ConfigurationAppDomain?", handler.Url);
        Assert.Contains("$top=1&$skip=2&$count=true", handler.Url);
        Assert.Contains("%26%24expand%3Dunsafe", handler.Url);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task FunctionBindsUnderscoredGuidInXAlias()
    {
        using var http = Connect(_ => """{"value":[{"NId":"abc","Val":"private"}]}""", out var handler);
        var id = Guid.NewGuid();
        var result = await new Tools(Catalog, connection).Function(Function,
            new() { ["ConfigurationAppDomain_Id"] = id }, new(["NId"]), default);
        Assert.False(result.IsError);
        Assert.Contains("abc", result.StructuredContent.ToString());
        Assert.DoesNotContain("private", result.StructuredContent.ToString());
        Assert.Contains($"GetConfigurationKeyList(function=@x)?@x={{\"ConfigurationAppDomain_Id\":\"{id}\"}}&$select=NId",
            Uri.UnescapeDataString(handler.Url));
        Assert.Equal(HttpMethod.Get, handler.Method);
    }

    [Fact]
    public async Task ErrorDoesNotRevealRequestOrResponse()
    {
        using var http = Connect(_ => """{"error":{"message":"server-secret"}}""", out var handler);
        handler.Status = HttpStatusCode.Forbidden;
        var result = await new Tools(Catalog, connection).Query(Entity, new(["NId"], "client-secret"), default);
        Assert.True(result.IsError);
        var error = result.StructuredContent!.Value;
        Assert.Equal("Forbidden", error.GetProperty("category").GetString());
        Assert.Equal(403, error.GetProperty("httpStatusCode").GetInt32());
        Assert.False(error.GetProperty("retryable").GetBoolean());
        Assert.DoesNotContain("secret", result.StructuredContent.ToString());
        Assert.DoesNotContain("secret", File.ReadAllText(Directory.GetFiles(connection.Directory).Single()));
    }

    private static Preview Prepare(CommandGate gate, Guid requestId, string name = "Example") =>
        gate.Prepare(Catalog.Get("command", Command), Json(new { NId = name }), requestId, "Domain1", "test");

    private static Task<bool> Accept(Preview p, CancellationToken ct) => Task.FromResult(true);

    [Fact]
    public async Task DisabledDeniedOrInvalidCommandsNeverSend()
    {
        using var http = Connect(_ => throw new Exception(), out var handler);
        var gate = new CommandGate(connection);
        var id = Guid.NewGuid();
        var preview = Prepare(gate, id);
        Assert.Throws<ToolError>(() => gate.Prepare(Catalog.Get("command", Command),
            Json(new { NId = "A", Extra = true }), id, "A", "test"));
        Assert.Throws<ToolError>(() => gate.Prepare(Catalog.Get("command", Command),
            Json(new { }), id, "A", "test"));
        await Assert.ThrowsAsync<ToolError>(() => gate.Execute(preview.PreviewId, (_, _) => Task.FromResult(false), default));
        await Assert.ThrowsAsync<ToolError>(() => gate.Execute(preview.PreviewId, Accept, default));
        var disabled = new CommandGate(connection with { Server = "" });
        await Assert.ThrowsAsync<ToolError>(() => disabled.Execute(Prepare(disabled, id).PreviewId, Accept, default));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("rejected")]
    [InlineData("unknown")]
    public async Task SameIdReplaysReceiptAcrossRestartAndRejectsPayloadChange(string outcome)
    {
        var createdId = Guid.NewGuid();
        using var http = Connect(_ => outcome switch
        {
            "succeeded" => JsonSerializer.Serialize(new { Succeeded = true, ConfigurationAppDomainId = createdId }),
            "rejected" => """{"Succeeded":false,"Error":{"ErrorCode":42,"ErrorMessage":"private"}}""",
            _ => throw new HttpRequestException("private")
        }, out var handler);
        var gate = new CommandGate(connection);
        var id = Guid.NewGuid();
        var result = await gate.Execute(Prepare(gate, id).PreviewId, Accept, default);
        Assert.Equal(outcome, result.Outcome);
        if (outcome == "succeeded") Assert.Equal(createdId, result.Ids["ConfigurationAppDomainId"]);
        if (outcome == "rejected") Assert.Equal(42, result.ErrorCode);
        if (outcome == "succeeded") Assert.Null(result.Failure);
        else
        {
            Assert.Equal(outcome == "rejected" ? OpcenterErrorCategory.BusinessError : OpcenterErrorCategory.Network,
                result.Failure!.Category);
            Assert.False(result.Failure.Retryable);
        }
        var restarted = new CommandGate(connection);
        var replay = await restarted.Execute(Prepare(restarted, id).PreviewId, (_, _) => throw new Exception(), default);
        Assert.Equal(outcome, replay.Outcome);
        Assert.Equal(result.Failure, replay.Failure);
        await Assert.ThrowsAsync<ToolError>(() =>
            restarted.Execute(Prepare(restarted, id, "Changed").PreviewId, Accept, default));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.EndsWith("/Configuration/odata/AddConfigurationAppDomain", handler.Url);
        Assert.Equal("""{"command":{"NId":"Example"}}""", handler.Body);
        foreach (var file in Directory.GetFiles(connection.Directory, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("private", File.ReadAllText(file));
            Assert.DoesNotContain("Example", File.ReadAllText(file));
        }
    }

    [Fact]
    public async Task ConcurrentApprovalsOnlySendOnce()
    {
        using var http = Connect(_ => """{"Succeeded":true}""", out var handler);
        var id = Guid.NewGuid();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Submit()
        {
            var gate = new CommandGate(connection);
            try { await gate.Execute(Prepare(gate, id).PreviewId, (_, _) => release.Task, default); }
            catch (ToolError e) { Assert.Contains("pending", e.Message); }
        }
        var calls = Task.WhenAll(Submit(), Submit());
        release.SetResult(true);
        await calls;
        Assert.Equal(1, handler.Calls);
    }

    private static HttpClient Connect(Func<HttpRequestMessage, string> respond, out Stub handler)
    {
        var http = new HttpClient(handler = new Stub(respond));
        OpcenterSdk.Configure("https://op.invalid", "Plant", http);
        return http;
    }

    private sealed class Stub(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        public int Calls;
        public string Url = "";
        public string? Body;
        public HttpMethod? Method;
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Url = request.RequestUri!.AbsoluteUri;
            Method = request.Method;
            Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(Status) { Content = new StringContent(respond(request)) };
        }
    }

    [Fact]
    public async Task NestedInputsAreDiscoverableAndRejectUnknownMembers()
    {
        var tools = new Tools(Catalog, connection);
        var target = Catalog.All.Single(e => e.Target.EndsWith(".SetInScheduling")).Target;
        var description = await tools.Describe("command", target);
        Assert.Contains("Values", description.StructuredContent.ToString());
        var gate = new CommandGate(connection);
        Assert.Throws<ToolError>(() => gate.Prepare(Catalog.Get("command", target),
            Json(new { NIds = new { WrongKey = true } }), Guid.NewGuid(), "A", "test"));
    }

    [Fact]
    public async Task WebApiDemoFiltersOrdersAndOnlyConfirmedWritesChangeTheSelectedRow()
    {
        using var http = new HttpClient(new DemoOpcenterHandler());
        OpcenterSdk.Configure("https://factory.invalid", httpClient: http);
        var project = new Catalog([typeof(FindOrders).Assembly]);
        var demo = connection with { Server = "https://factory.invalid" };
        var tools = new Tools(project, demo);
        var view = await tools.Query("Factory.OrderView", new(["NId"]), default);
        Assert.False(view.IsError);
        Assert.Equal(3, view.StructuredContent!.Value.GetProperty("returned").GetInt32());
        var query = new PageQuery(["NId", "IsConfirmed"], "startswith(NId,'WO-')", "NId asc", Count: true);
        async Task<JsonElement> Page(PageQuery options)
        {
            var response = await tools.Query("Factory.Orders", options, default);
            Assert.False(response.IsError);
            return response.StructuredContent!.Value;
        }

        var first = await Page(query with { Top = 1, Skip = 1, OrderBy = "NId desc" });
        Assert.Equal(2, first.GetProperty("count").GetInt32());
        Assert.Equal("WO-1001", first.GetProperty("rows")[0].GetProperty("NId").GetString());
        Assert.True((await tools.Query("Factory.Orders", query with { Filter = "unsupported()" }, default)).IsError);
        var function = await tools.Function("Factory.FindOrders", new() { ["Prefix"] = "MO-" }, new(["NId"]), default);
        Assert.Equal("MO-2001", function.StructuredContent!.Value.GetProperty("rows")[0].GetProperty("NId").GetString());

        var gate = new CommandGate(demo);
        var requestId = Guid.NewGuid();
        Task<Receipt> Submit(Guid id, bool agree)
        {
            var preview = gate.Prepare(project.Get("command", "Factory.ConfirmOrder"),
                Json(new { Order = new { NId = "WO-1001" } }), id, "WO-1001", "demo");
            return gate.Execute(preview.PreviewId, (_, _) => Task.FromResult(agree), default);
        }
        await Assert.ThrowsAsync<ToolError>(() => Submit(requestId, false));
        Assert.False((await Page(query)).GetProperty("rows")[0].GetProperty("IsConfirmed").GetBoolean());
        var receipt = await Submit(requestId, true);
        Assert.Equal("succeeded", receipt.Outcome);
        var after = (await Page(query)).GetProperty("rows");
        Assert.True(after[0].GetProperty("IsConfirmed").GetBoolean());
        Assert.False(after[1].GetProperty("IsConfirmed").GetBoolean());
        Assert.Equal(receipt.TimeUtc, (await Submit(requestId, true)).TimeUtc);
        Assert.Equal(409, (await Submit(Guid.NewGuid(), true)).ErrorCode);
    }

    [Fact]
    public void ContractAssemblySelectionIsExplicit()
    {
        var assembly = typeof(FactoryOrder).Assembly;
        var only = new Catalog([assembly, assembly]);
        Assert.Equal(4, only.All.Count());
        Assert.Equal(typeof(FactoryOrder), only.Get("entity", "Factory.Orders").Output);
        Assert.Equal(typeof(OrderView), only.Get("entity", "Factory.OrderView").Output);
        Assert.False(only.Contains("entity", Entity));
        Assert.False(Catalog.Contains("entity", "Factory.Orders"));
    }

    [Fact]
    public async Task LiveWithoutDiscoveryListsAllContractsButOnlyEnablesReads()
    {
        var settings = new McpSettings { Assemblies = [Plugin], AuditDirectory = connection.Directory };
        var catalog = settings.LoadCatalog(AppContext.BaseDirectory);
        var live = settings.Connect(connection.Server, connection.User, connection.Plant);
        var tools = new Tools(catalog, live);
        var result = await tools.Search(enabledOnly: true);
        Assert.Equal(Catalog.All.Count() + 4, Data(await tools.Search()).GetProperty("total").GetInt32());
        Assert.Equal(catalog.All.Count(e => e.Kind != "command"), Data(result).GetProperty("total").GetInt32());
        Assert.Equal(0, Data(await tools.Search(kind: "command", enabledOnly: true)).GetProperty("total").GetInt32());

        using var http = Connect(_ => """{"value":[]}""", out var handler);
        var page = await tools.Query("Material.MaterialLot", new(["Id"]), default);
        Assert.False(page.IsError);
        Assert.Equal(1, handler.Calls);
    }

    private static JsonElement Data(CallToolResult result)
    {
        Assert.False(result.IsError, result.StructuredContent.ToString());
        return result.StructuredContent!.Value;
    }

    [Fact]
    public async Task CapabilitiesAreLocalAndFreshProbesDoNotExposeRecords()
    {
        using var http = Connect(r => r.RequestUri!.AbsolutePath.EndsWith("$metadata")
            ? DemoOpcenterHandler.Metadata : """{"value":[{"NId":"private-row"}]}""", out var handler);
        var offline = new Tools(Catalog, connection with { Server = "" });
        Assert.Equal("Offline", Data(await offline.Capabilities()).GetProperty("mode").GetString());
        Assert.True((await offline.Metadata("Factory")).IsError);
        var tools = new Tools(Catalog, connection);
        async Task<string?> Status() => Data(await tools.Capabilities()).GetProperty("connection").GetProperty("status").GetString();
        Assert.Equal("NotChecked", await Status());
        Assert.True((await tools.CheckConnection("../Factory?token=private-token")).IsError);
        Assert.DoesNotContain("private-token", File.ReadAllText(Directory.GetFiles(connection.Directory).Single()));
        Assert.Equal(0, handler.Calls);
        Data(await tools.Metadata("Factory"));
        var result = Data(await tools.CheckConnection("Factory", "Orders"));
        Assert.Equal(1, result.GetProperty("query").GetProperty("returnedCount").GetInt32());
        Assert.DoesNotContain("private-row", result.ToString());
        Assert.Equal("Verified", await Status());
        Assert.Equal(3, handler.Calls);
        handler.Status = HttpStatusCode.Forbidden;
        var failed = await tools.CheckConnection("Factory");
        Assert.True(failed.IsError);
        Assert.Equal("Forbidden", failed.StructuredContent!.Value.GetProperty("failure").GetProperty("category").GetString());
        Assert.Equal("Failed", await Status());
        Assert.Equal(4, handler.Calls);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task MetadataCacheSeparatesAppsExpiresAndDropsFailedRefreshes()
    {
        var xml = DemoOpcenterHandler.Metadata;
        using var http = Connect(_ => xml, out var handler);
        var clock = new TestClock();
        var cache = new MetadataCache(30, clock);
        Assert.False((await cache.Get("Factory", false, default)).Cached);
        Assert.True((await cache.Get("Factory", false, default)).Cached);
        Assert.False((await cache.Get("Other", false, default)).Cached);
        clock.Now += TimeSpan.FromMinutes(30);
        Assert.False((await cache.Get("Factory", false, default)).Cached);
        Assert.Equal(3, handler.Calls);
        var tools = new Tools(Catalog, connection);
        Data(await tools.Metadata("Factory"));
        xml = "<html>private-error</html>";
        var invalid = await tools.Metadata("Factory", refresh: true);
        Assert.True(invalid.IsError);
        Assert.Equal("InvalidResponse", invalid.StructuredContent!.Value.GetProperty("category").GetString());
        Assert.DoesNotContain("private-error", invalid.StructuredContent.ToString());
        xml = DemoOpcenterHandler.Metadata;
        Assert.False(Data(await tools.Metadata("Factory")).GetProperty("cached").GetBoolean());
        var disabled = new MetadataCache(0);
        await disabled.Get("Factory", false, default);
        Assert.False((await disabled.Get("Factory", false, default)).Cached);
        Assert.Equal(8, handler.Calls);
    }

    [Fact]
    public async Task MetadataUsesPublishedNamesKeysAndPagedFieldSelection()
    {
        using var http = Connect(_ => DemoOpcenterHandler.Metadata, out var handler);
        var tools = new Tools(Catalog, connection);
        Assert.True((await tools.Metadata("Factory", take: 101)).IsError);
        Assert.True((await tools.Metadata("Factory", fields: ["NId"])).IsError);
        Assert.Equal(0, handler.Calls);
        var page = Data(await tools.Metadata("Factory", "Orders", fields: ["Id", "NId"], skip: 1, take: 1));
        Assert.Equal("Factory.FactoryOrder", page.GetProperty("entityType").GetString());
        Assert.Equal("Id", page.GetProperty("keys")[0].GetString());
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(64, page.GetProperty("properties")[0].GetProperty("maxLength").GetInt32());
        Assert.True((await tools.Metadata("Factory", "Orders", fields: ["bad"])).IsError);
        Assert.True((await tools.Metadata("Factory", "FactoryOrder")).IsError);
        Assert.Equal(1, Data(await tools.Metadata("Factory", section: "functions")).GetProperty("total").GetInt32());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CompareMetadataDistinguishesDifferencesFromMissingEvidence()
    {
        var xml = DemoOpcenterHandler.Metadata
            .Replace("Name='IsConfirmed' Type='Edm.Boolean'", "Name='IsConfirmed' Type='Edm.String'")
            .Replace("Name='AId'", "Name='SiteId'")
            .Replace("ConfirmOrder", "AnotherAction");
        using var http = Connect(_ => xml, out var handler);
        var tools = new Tools(new Catalog([typeof(FindOrders).Assembly]), connection);
        Data(await tools.Metadata("Factory"));
        var result = Data(await tools.CompareMetadata("Factory", "Orders"));
        Assert.True(result.GetProperty("cached").GetBoolean());
        Assert.Equal("Different", result.GetProperty("status").GetString());
        var fields = result.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.Equal("MissingLocal", fields["SiteId"].GetProperty("status").GetString());
        Assert.Equal("MissingRemote", fields["AId"].GetProperty("status").GetString());
        Assert.Contains("Type", fields["IsConfirmed"].GetProperty("differences").ToString());
        Assert.Contains("MaxLength", fields["NId"].GetProperty("unknown").ToString());
        Assert.Equal("NotDeclared", Data(await tools.CompareMetadata("Factory", "ConfirmOrder", "command")).GetProperty("status").GetString());
        var function = Data(await tools.CompareMetadata("Factory", "FindOrders", "function"));
        Assert.Equal("Prefix", function.GetProperty("fields")[0].GetProperty("name").GetString());
        Assert.Equal(1, handler.Calls);
        xml = DemoOpcenterHandler.Metadata;
        var command = Data(await tools.CompareMetadata("Factory", "ConfirmOrder", "command", refresh: true));
        Assert.Equal("Unknown", command.GetProperty("status").GetString());
        Assert.Equal("Order", command.GetProperty("fields")[0].GetProperty("name").GetString());
        Assert.Equal(2, handler.Calls);
        Assert.Equal(HttpMethod.Get, handler.Method);
    }

    private const string Plugin = "plugins/Factory.WebApi.dll";

    [Fact]
    public void FactoryWebApiMainDllAloneExposesAllFourContracts()
    {
        var settings = new McpSettings
        {
            IncludeStandardContracts = false,
            Assemblies = ["plugins/sample-only/Factory.WebApi.dll"]
        };
        var project = settings.LoadCatalog(AppContext.BaseDirectory);
        var scan = Assert.Single(project.Scans);
        Assert.Equal("Factory.WebApi", scan.Name);
        Assert.NotNull(scan.Source.EntryPoint);
        Assert.Empty(scan.Issues);
        Assert.Equal(4, project.All.Count());
        Assert.True(project.Contains("entity", "Factory.Orders"));
        Assert.True(project.Contains("entity", "Factory.OrderView"));
        Assert.True(project.Contains("function", "Factory.FindOrders"));
        Assert.True(project.Contains("command", "Factory.ConfirmOrder"));
    }

    [Fact]
    public void WebApiMainDllKeepsValidContractsAndReportsMissingDependenciesByType()
    {
        var settings = new McpSettings
        {
            IncludeStandardContracts = false,
            Assemblies = ["plugins/main-only/OrdersApi.dll"]
        };
        var project = settings.LoadCatalog(AppContext.BaseDirectory);
        var issues = Assert.Single(project.Scans).Issues;
        Assert.Equal(4, project.All.Count());
        Assert.True(project.Contains("entity", "Factory.Orders"));
        Assert.True(project.Contains("function", "Factory.FindOrders"));
        Assert.True(project.Contains("command", "Factory.ConfirmOrder"));
        Assert.False(project.Contains("command", "Parts.UpdatePart"));
        Assert.Throws<ToolError>(() => project.Get("command", "Parts.UpdatePart"));
        Assert.Contains(issues, i => i.Type == "OrdersController" && i.Severity == "warning");
        Assert.DoesNotContain(issues, i => i.Type == "PartsService");
        Assert.Contains(issues, i => i.Type == "PartView" && i.Stage == "output" && i.Severity == "error");
        Assert.Contains(issues, i => i.Type == "UpdatePart" && i.Stage == "input" && i.Severity == "error");
        Assert.Contains(issues, i => i.Type == "FindPart" && i.Severity == "error");
        Assert.All(issues, i => Assert.Equal("ApiSupport.dll", i.Dependency));
        Assert.DoesNotContain(AppContext.BaseDirectory, Json(issues).ToString());
    }

    [Fact]
    public void RestoringPrivateDependencyRecoversWebApiContractsWithoutRegisteringTheDependency()
    {
        var settings = new McpSettings
        {
            IncludeStandardContracts = false,
            Assemblies = ["plugins/complete/OrdersApi.dll"]
        };
        var project = settings.LoadCatalog(AppContext.BaseDirectory);
        Assert.Empty(Assert.Single(project.Scans).Issues);
        Assert.Equal(7, project.All.Count());
        Assert.True(project.Contains("entity", "Parts.PartView"));
        Assert.True(project.Contains("function", "Parts.FindPart"));
        Assert.True(project.Contains("command", "Parts.UpdatePart"));
    }

    [Fact]
    public void ConfiguredNet6DllSharesTheSdkAndProvidesXmlComments()
    {
        var settings = new McpSettings
        {
            IncludeStandardContracts = false,
            Assemblies = [Plugin, Plugin, "plugins/other/Opcenter.Mcp.Tests.dll"]
        };
        var project = settings.LoadCatalog(AppContext.BaseDirectory);
        Assert.Equal(5, project.All.Count());
        Assert.True(project.Contains("entity", "Other.WorkCell"));
        var order = project.Get("entity", "Factory.Orders");
        Assert.NotEqual(typeof(FactoryOrder).Assembly, order.Output.Assembly);
        Assert.Equal(typeof(Entity<>), order.Output.BaseType!.GetGenericTypeDefinition());
        Assert.Contains("示例工单", order.Summary);
        Assert.False(settings.Connect("", "", "").Enabled);
    }

    [Fact]
    public void MissingOrAmbiguousContractsFailAtStartup()
    {
        Assert.Throws<InvalidOperationException>(() => new Catalog([typeof(McpSettings).Assembly]));
        Assert.Empty(new McpSettings { IncludeStandardContracts = false }.LoadCatalog(connection.Directory).All);
        Assert.Throws<FileNotFoundException>(() =>
            new McpSettings { Assemblies = ["plugins/missing.dll"] }.LoadCatalog(connection.Directory));
        var settings = new McpSettings
        {
            IncludeStandardContracts = false,
            Assemblies = [Plugin, "plugins/duplicate/Factory.WebApi.dll"]
        };
        var error = Assert.Throws<InvalidOperationException>(() =>
            settings.LoadCatalog(AppContext.BaseDirectory));
        Assert.Contains("Ambiguous", error.Message);
    }

    [Theory]
    [InlineData("plugins/../other.dll")]
    [InlineData("plugins2/other.dll")]
    [InlineData("plugins/file.json")]
    public void RegistrationRejectsPathsOutsidePluginDirectory(string path)
    {
        Assert.Throws<InvalidOperationException>(() =>
            new McpSettings { IncludeStandardContracts = false, Assemblies = [path] }.LoadCatalog(connection.Directory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisteredProjectToolsUseHostSdkAndRequireMcpApproval(bool approve)
    {
        var handler = new Stub(request => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("$metadata") => DemoOpcenterHandler.Metadata,
            var path when path.EndsWith("$openapi") => DemoOpcenterHandler.OpenApi,
            _ => request.Method == HttpMethod.Get ? """{"value":[{"NId":"Demo","Internal":"omit"}]}""" : """{"Succeeded":true}"""
        });
        var optionsForDiscovery = new DiscoverySettings { Apps = ["Factory"] };
        var transport = new DiscoveryTransport(handler, optionsForDiscovery);
        using var http = new HttpClient(transport);
        OpcenterSdk.Configure("https://op.invalid", "Plant", http);
        var services = new ServiceCollection();
        services.AddLogging();
        var settings = new McpSettings
        {
            Assemblies = [Plugin],
            AuditDirectory = connection.Directory
        };
        var catalog = settings.LoadCatalog(AppContext.BaseDirectory);
        var live = settings.Connect(connection.Server, connection.User, connection.Plant);
        var discovery = new CatalogDiscovery(optionsForDiscovery, live, catalog, transport);
        Assert.True((await discovery.Refresh(null, "startup", default)).Succeeded);
        services.AddMcpServer().WithTools(new Tools(catalog, live, discovery: discovery));
        await using var provider = services.BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var input = new Pipe();
        var output = new Pipe();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        await using var server = McpServer.Create(
            new StreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream()), options);
        var run = server.RunAsync(ct);
        string? message = null;
        var clientOptions = new McpClientOptions
        {
            Handlers = new()
            {
                ElicitationHandler = (request, _) =>
                {
                    message = request?.Message;
                    return ValueTask.FromResult(new ElicitResult
                    {
                        Action = "accept", Content = new Dictionary<string, JsonElement> { ["approve"] = Json(approve) }
                    });
                }
            }
        };
        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream()), clientOptions, cancellationToken: ct))
        {
            async Task<JsonElement> Call(string name, object args)
            {
                var response = await client.CallToolAsync(name, Json(args).EnumerateObject()
                    .ToDictionary(p => p.Name, p => (object?)p.Value), cancellationToken: ct);
                Assert.False(response.IsError, response.StructuredContent.ToString());
                return response.StructuredContent!.Value;
            }

            Assert.Equal(12, (await client.ListToolsAsync(cancellationToken: ct)).Count);
            var standard = await Call("opcenter_describe", new { kind = "entity", target = Entity });
            Assert.Equal("Opcenter.Sdk", standard.GetProperty("assembly").GetString());
            var project = await Call("opcenter_search", new { text = "Factory.", enabledOnly = true });
            Assert.Equal(4, project.GetProperty("total").GetInt32());
            var command = await Call("opcenter_describe", new { kind = "command", target = "Factory.ConfirmOrder" });
            Assert.Equal("Factory.WebApi", command.GetProperty("assembly").GetString());
            Assert.Contains("NId", command.GetProperty("parameters").ToString());
            var query = new { select = new[] { "NId" } };
            var rows = await Call("opcenter_query", new { target = "Factory.Orders", query });
            Assert.Contains("Demo", rows.ToString());
            Assert.DoesNotContain("omit", rows.ToString());
            Assert.Contains("/Plant/Application/Factory/odata/Orders?", handler.Url);
            await Call("opcenter_reading_function", new { target = "Factory.FindOrders", parameters = new { Prefix = "D" }, query });
            Assert.Contains("FindOrders(function=@x)?@x={\"Prefix\":\"D\"}", Uri.UnescapeDataString(handler.Url));
            var preview = await Call("opcenter_preview_command", new
            {
                target = "Factory.ConfirmOrder", parameters = new { Order = new { NId = "Demo" } },
                requestId = Guid.NewGuid(), businessId = "Demo", reason = "测试"
            });
            var previewId = preview.GetProperty("PreviewId").GetGuid();
            Assert.Equal(4, handler.Calls);
            var result = await client.CallToolAsync("opcenter_execute_command",
                new Dictionary<string, object?> { ["previewId"] = previewId }, cancellationToken: ct);
            Assert.Contains("Demo", message);
            Assert.Contains("测试", message);
            Assert.Equal(approve, result.IsError != true);
            Assert.Equal(approve ? 7 : 4, handler.Calls);
            if (approve)
            {
                Assert.EndsWith("/Factory/odata/ConfirmOrder", handler.Url);
                Assert.Equal("""{"command":{"Order":{"NId":"Demo"}}}""", handler.Body);
            }
        }
        await input.Writer.CompleteAsync();
        await run.WaitAsync(ct);
    }
}
