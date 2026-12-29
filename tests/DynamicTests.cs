using System.Text.Json;
using Factory.Demo;
using Opcenter.Sdk;
using Xunit;

namespace Opcenter.Mcp.Tests;

public sealed partial class OpcenterTests
{
    [Fact]
    public async Task OnDemandReadsPublishedEntitiesAndFunctionsWithoutLocalTypes()
    {
        var stub = new Stub(request => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("$metadata") => DemoOpcenterHandler.Metadata.Replace(
                "<Property Name='IsConfirmed'", "<NavigationProperty Name='Properties' Type='Collection(Factory.OrderView)'/><Property Name='IsConfirmed'"),
            var path when path.EndsWith("$openapi") => DemoOpcenterHandler.OpenApi,
            _ => """{"value":[{"NId":"A","Secret":"hidden","Properties":[{"NId":"B","Secret":"hidden"},{"NId":"C"}]}]}"""
        });
        var settings = new DiscoverySettings { LoadMode = AppLoadMode.OnDemand };
        var transport = new DiscoveryTransport(stub, settings);
        using var http = new HttpClient(transport);
        OpcenterSdk.Configure(o =>
        {
            o.ServerAddress = connection.Server;
            o.HttpClient = http;
            o.LoadMode = settings.Mode;
        });
        var empty = new Catalog([]);
        var discovery = new CatalogDiscovery(settings, connection, empty, transport);
        var agent = new Tools(empty, connection, discovery: discovery);
        Assert.Empty((await discovery.Refresh(null, "timer", default)).Apps);
        Assert.Equal(0, stub.Calls);
        var search = Data(await agent.Search("ord", "entity", true, app: "Factory"));
        Assert.Equal("published", search.GetProperty("items")[0].GetProperty("source").GetString());
        Assert.Equal(["Factory"], discovery.Apps);
        var shape = Data(await agent.Describe("entity", "Factory.Orders"));
        Assert.Equal("Properties", shape.GetProperty("navigation")[0].GetProperty("name").GetString());
        var query = new PageQuery(["NId"], OrderBy: "NId asc,Id desc", Expand: [new("Properties", ["NId"], 1)]);
        var page = Data(await agent.Query("Factory.Orders", query, default));
        Assert.Contains("$expand=Properties($select=NId;$top=1)", Uri.UnescapeDataString(stub.Url));
        Assert.Contains("$orderby=NId asc,Id desc", Uri.UnescapeDataString(stub.Url));
        Assert.DoesNotContain("hidden", page.GetRawText());
        Assert.True(page.GetProperty("truncated").GetBoolean());
        Assert.Equal(1, page.GetProperty("rows")[0].GetProperty("Properties").GetArrayLength());
        Assert.True((await agent.Query("Factory.Orders", query with { Expand = [new("Properties", ["Unknown"])] }, default)).IsError);
        var command = Data(await agent.Describe("command", "Factory.ConfirmOrder"));
        Assert.True(command.GetProperty("example").GetProperty("parameters").GetProperty("Order").TryGetProperty("NId", out _));
        Assert.True((await agent.Function("Factory.FindOrders", new(), new(["NId"]), default)).IsError);
        var rows = Data(await agent.Function("Factory.FindOrders", new() { ["Prefix"] = "private" }, new(["NId"]), default));
        Assert.Equal("A", rows.GetProperty("rows")[0].GetProperty("NId").GetString());
        Assert.Contains("FindOrders(function=@x)", Uri.UnescapeDataString(stub.Url));
        var calls = agent.Recent(2);
        Assert.Equal("ok", calls[0].Outcome);
        Assert.Equal("failed", calls[1].Outcome);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(calls));
    }

    [Fact]
    public async Task ChineseKeywordsFindStandardContractsAndRecentCallsAreBounded()
    {
        var agent = new Tools(Catalog, connection with { Server = "" });
        var data = Data(await agent.Search("物料", "entity", app: "Material"));
        Assert.Contains("Material.Material", data.GetRawText());
        for (var i = 0; i < 103; i++) await agent.Search(take: -1);
        Assert.Equal(100, agent.Recent(120).Length);
    }

    [Fact]
    public async Task FirstFunctionPageOmitsSkipAndLaterPagesRequireAnExplicitSort()
    {
        using var http = Connect(_ => """{"value":[]}""", out var stub);
        var agent = new Tools(Catalog, connection);
        var parameters = new System.Text.Json.Nodes.JsonObject { ["ConfigurationAppDomain_Id"] = Guid.NewGuid() };
        Data(await agent.Function(Function, parameters, new(["NId"], Top: 3), default));
        Assert.Contains("$select=NId&$top=3", stub.Url);
        Assert.DoesNotContain("$skip", stub.Url);
        Assert.True((await agent.Function(Function, parameters, new(["NId"], Skip: 3), default)).IsError);
        Assert.Equal(1, stub.Calls);
        Data(await agent.Function(Function, parameters, new(["NId"], OrderBy: "NId", Skip: 3), default));
        Assert.Contains("$skip=3&$orderby=NId", stub.Url);
    }

    [Fact]
    public async Task EmptyQueryableResultUsesLocalColumnsOrOnlyExplicitIdentifiers()
    {
        var server = new Deployment { Metadata = DemoOpcenterHandler.Metadata
            .Replace("Collection(Factory.OrderView)", "Collection(System.Linq.IQueryable)")
            .Replace("</edmx:DataServices>", "<Schema Namespace='System.Linq' xmlns='http://docs.oasis-open.org/odata/ns/edm'><ComplexType Name='IQueryable'/></Schema></edmx:DataServices>") };
        using var http = Setup(server, out var discovery);
        var published = await discovery.Find("function", "Factory.FindOrders", false, default);
        Assert.True(published!.OpenResult);
        var local = FactoryCatalog.Get("function", published.Target);
        Assert.Equal("local", Json(published.Describe(local, false)).GetProperty("outputSource").GetString());
        new PageQuery(["NId"]).Validate(published, local);
        Assert.Throws<ToolError>(() => new PageQuery(["Missing"]).Validate(published, local));
        new PageQuery(["ProjectColumn"]).Validate(published);
        Assert.Throws<ToolError>(() => new PageQuery(["*"]).Validate(published));
        Assert.Throws<ToolError>(() => new PageQuery(["NId,Other"]).Validate(published));
        Assert.Throws<ToolError>(() => new PageQuery(["NId"], OrderBy: "Unknown").Validate(published));
    }

    [Fact]
    public async Task ApprovalCannotSubmitWhenOpenApiGoesMissing()
    {
        var server = new Deployment();
        using var http = Setup(server, out var discovery);
        var gate = new CommandGate(connection, discovery);
        var preview = await gate.PreparePublished("Factory.ConfirmOrder", Json(new { Order = new { NId = "test" } }),
            Guid.NewGuid(), "test", "test", default);
        server.ApiStatus = System.Net.HttpStatusCode.NotFound;
        await Assert.ThrowsAsync<ToolError>(() => gate.Execute(preview.PreviewId, Accept, default));
        Assert.Equal(0, server.Writes);
    }
}
