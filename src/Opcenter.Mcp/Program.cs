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
if (settings.Port is < 1 or > 65535) throw new InvalidOperationException("Invalid Mcp:Port.");
var origin = $"http://127.0.0.1:{settings.Port}";
builder.WebHost.UseUrls(origin);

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
using var http = new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

OpcenterSdk.MaxEventBodyBytes = 0;
byte[]? authorization = null;
Connection connection;
switch (mode)
{
    case "Offline":
        connection = settings.Connect("", "", "");
        break;
    case "Demo":
        connection = settings.Connect("https://factory.invalid", "demo-operator", "", demo: true);
        OpcenterSdk.Configure(connection.Server, httpClient: http);
        break;
    case "Live":
        var server = builder.Configuration["Opcenter:Server"];
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Opcenter:Server must be an HTTPS origin.");
        var token = Required("Mcp:AccessToken");
        if (token.Any(c => c <= ' ' || c >= 127))
            throw new InvalidOperationException("Mcp:AccessToken must be a single ASCII token without the Bearer prefix.");
        authorization = Encoding.UTF8.GetBytes("Bearer " + token);
        connection = settings.Connect(uri.GetLeftPart(UriPartial.Authority), Required("Opcenter:Username"),
            builder.Configuration["Opcenter:PlantId"]?.Trim() ?? "");
        OpcenterSdk.Configure(connection.Server, connection.Plant, http, connection.User, Required("Opcenter:Password"));
        break;
    default:
        throw new InvalidOperationException("Opcenter:Mode must be Offline, Demo or Live.");
}

var cacheMinutes = builder.Configuration.GetValue("Metadata:CacheMinutes", 30);
if (cacheMinutes is < 0 or > 1440) throw new InvalidOperationException("Metadata:CacheMinutes must be 0–1440.");
CatalogDiscovery? discovery = null;
if (connection.Enabled && discoverySettings.Enabled)
{
    discovery = new CatalogDiscovery(discoverySettings, connection, catalog, transport);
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
    app.Logger.LogInformation("All {Count} loaded contracts are enabled. Opcenter permissions apply. Commands require approval.", catalog.All.Count());
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) ||
        request.Host.Host != "127.0.0.1" || (request.Host.Port ?? 80) != settings.Port ||
        (request.Headers.TryGetValue("Origin", out var value) && value != origin))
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
app.MapGet("/diagnostics/assemblies", () => Results.Ok(new
{
    status, mode, assemblies = diagnostics
}));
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
    enabled = discovery != null, apps = discovery?.Status()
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
