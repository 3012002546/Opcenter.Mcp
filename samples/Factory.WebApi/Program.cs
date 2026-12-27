using Factory.Demo;
using Opcenter.Sdk;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5067");
builder.Services.AddControllers();

// This process owns its own simulated OP connection. MCP never runs this entry point.
using var http = new HttpClient(new DemoOpcenterHandler());
OpcenterSdk.Configure("https://factory.invalid", httpClient: http);

var app = builder.Build();
app.MapControllers();
app.Run();
