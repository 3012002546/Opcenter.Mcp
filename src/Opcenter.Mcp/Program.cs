using System.Net;
using System.Security.Cryptography;
using System.Text;
using Factory.Demo;
using ModelContextProtocol.AspNetCore;
using Opcenter.Mcp;
using Opcenter.Sdk;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Services.AddWindowsService(options => options.ServiceName = "Opcenter.Mcp");
var settings = builder.Configuration.GetRequiredSection("Mcp").Get<McpSettings>()!;
// In-process IIS uses its own site bindings. Only standalone Kestrel opens this port.
builder.WebHost.ConfigureKestrel(options =>
{
    if (settings.Port is < 1 or > 65535) throw new InvalidOperationException("Invalid Mcp:Port.");
    options.Listen(IPAddress.Any, settings.Port);
});

var catalog = settings.LoadCatalog(AppContext.BaseDirectory);
var mode = builder.Configuration["Opcenter:Mode"] ?? "Offline";
if (builder.Environment.IsEnvironment("Demo") && mode != "Demo")
    throw new InvalidOperationException("The Demo environment only supports Opcenter:Mode=Demo.");
var discoverySettings = builder.Configuration.GetSection("Discovery").Get<DiscoverySettings>() ?? new();
discoverySettings.Validate();
var transport = new DiscoveryTransport(mode == "Demo" ? new DemoOpcenterHandler() : new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
}, discoverySettings);
using var http = new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 32 * 1024 * 1024 };

OpcenterSdk.MaxEventBodyBytes = 0;
var cacheMinutes = builder.Configuration.GetValue("Metadata:CacheMinutes", 30);
if (cacheMinutes is < 0 or > 1440) throw new InvalidOperationException("Metadata:CacheMinutes must be 0–1440.");
byte[]? authorization = null;
Connection connection;
switch (mode)
{
    case "Offline":
        connection = settings.Connect("", "", "");
        break;
    case "Demo":
        connection = settings.Connect("https://factory.invalid", "demo-operator", "", demo: true);
        break;
    case "Live":
        var server = HttpEndpoints.OpcenterServer(builder.Configuration["Opcenter:Server"]);
        var token = Required("Mcp:AccessToken");
        if (token.Any(c => c <= ' ' || c >= 127))
            throw new InvalidOperationException("Mcp:AccessToken must be a single ASCII token without the Bearer prefix.");
        authorization = Encoding.UTF8.GetBytes("Bearer " + token);
        connection = settings.Connect(server, Required("Opcenter:Username"),
            builder.Configuration["Opcenter:PlantId"]?.Trim() ?? "");
        break;
    default:
        throw new InvalidOperationException("Opcenter:Mode must be Offline, Demo or Live.");
}

if (connection.Enabled)
    OpcenterSdk.Configure(o =>
    {
        o.ServerAddress = connection.Server;
        o.PlantId = connection.Plant;
        o.HttpClient = http;
        o.LoadMode = discoverySettings.Mode;
        o.Apps = discoverySettings.Apps;
        o.CacheDuration = TimeSpan.FromMinutes(Math.Max(1, cacheMinutes)); // A zero TTL is enforced by Find before each call.
        if (!connection.Demo)
        {
            o.Username = connection.User;
            o.Password = Required("Opcenter:Password");
        }
    });
CatalogDiscovery? discovery = null;
if (connection.Enabled && discoverySettings.Enabled)
{
    discovery = new CatalogDiscovery(discoverySettings, connection, catalog, transport, cacheMinutes: cacheMinutes);
    builder.Services.AddSingleton(discovery);
    builder.Services.AddSingleton(discoverySettings);
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddHostedService<DiscoveryWorker>();
}
var tools = new Tools(catalog, connection, cacheMinutes, discovery);
builder.Services.AddMcpServer()
    .WithTools(tools)
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateful);

var app = builder.Build();
if (mode == "Live")
    app.Logger.LogInformation("Loaded {Count} local contracts. Opcenter permissions apply. Commands require approval.", catalog.All.Count());
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (!HttpEndpoints.IsSameOrigin(request))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (authorization != null && request.Path != "/health" &&
        !CryptographicOperations.FixedTimeEquals(authorization, Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString())))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return;
    }
    await next(context);
});

var counts = catalog.All.GroupBy(e => e.Kind).ToDictionary(group => group.Key, group => group.Count());
var diagnostics = catalog.Scans.Select(scan =>
{
    foreach (var issue in scan.Issues)
        app.Logger.Log(issue.Severity == "error" ? LogLevel.Error : LogLevel.Warning,
            "{Assembly} / {Type} ({Stage}, {Error}): {Message}", scan.Name, issue.Type, issue.Stage, issue.Error, issue.Message);
    var contracts = catalog.All.Where(e => e.Definition.Assembly == scan.Source)
        .Select(e => new { kind = e.Kind, target = e.Target, enabled = connection.Enabled }).ToArray();
    return new { assembly = scan.Name, file = Path.GetFileName(scan.Source.Location),
        contractCount = contracts.Length, contracts, issues = scan.Issues };
}).ToArray();
var degraded = diagnostics.Any(d => d.issues.Any(i => i.Severity == "error"));
var status = degraded ? "degraded" : "ok";
app.MapGet("/health", () => Results.Ok(new { status, mode, contracts = counts }));
app.MapGet("/diagnostics/assemblies", () =>
{
    var available = discovery?.Remote().Where(e => e.Enabled).Select(e => (e.Kind, e.Target)).ToHashSet();
    var assemblies = diagnostics.Select(d => new
    {
        d.assembly, d.file, d.contractCount, d.issues,
        contracts = d.contracts.Select(e => new
        {
            e.kind, e.target,
            enabled = e.enabled && (available?.Contains((e.kind, e.target)) ?? (e.kind != "command" || connection.Demo))
        })
    });
    return Results.Ok(new { status, mode, assemblies });
});
app.MapGet("/diagnostics/calls", (int? take, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (take is < 1 or > 100) return Results.BadRequest();
    return Results.Ok(new { items = tools.Recent(take ?? 30) });
});
app.MapMcp("/mcp");
app.MapPost("/management/discovery/refresh", async (RefreshRequest body, HttpContext context, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (discovery == null) return Results.Conflict(new { error = "Discovery is disabled." });
    if (body.All == (body.Apps != null)) return Results.BadRequest(new { error = "Specify apps or all=true." });
    try
    {
        var batch = await discovery.Refresh(body.Apps, "deployment", ct);
        app.Logger.LogInformation("Deployment refresh completed for {Count} Apps, succeeded={Succeeded}",
            batch.Apps.Length, batch.Succeeded);
        return Results.Json(batch, statusCode: batch.Succeeded ? 200 : 502);
    }
    catch (ToolError e) { return Results.BadRequest(new { error = e.Message }); }
});
app.MapGet("/diagnostics/discovery", () => Results.Ok(new
{
    enabled = discovery != null, loadMode = discoverySettings.Mode.ToString(), apps = discovery?.Status()
}));
app.MapGet("/diagnostics/discovery/changes", (string? app, int? skip, int? take) =>
{
    if (discovery == null) return Results.Conflict(new { error = "Discovery is disabled." });
    if (skip < 0 || take is < 1 or > 100 || app != null && !discovery.Tracks(app)) return Results.BadRequest();
    var changes = discovery.History(app).ToArray();
    return Results.Ok(new { total = changes.Length, items = changes.Skip(skip ?? 0).Take(take ?? 30) });
});
app.MapGet("/diagnostics/connection", async (string app, string? entity, HttpContext context, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var result = await tools.CheckConnection(app, entity, ct);
    var data = result.StructuredContent!.Value;
    return Results.Json(data, statusCode: result.IsError == true
        ? (data.TryGetProperty("failure", out _) ? 502 : 400) : 200);
});
app.Run();

string Required(string key) =>
    builder.Configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidOperationException($"Missing {key} in appsettings.json for Live mode.");

internal sealed record RefreshRequest(string[]? Apps = null, bool All = false);
