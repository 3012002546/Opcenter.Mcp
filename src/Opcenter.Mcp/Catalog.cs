using System.Reflection;
using System.Text.Json;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed class ToolError(string message, OpcenterErrorCategory category = OpcenterErrorCategory.InvalidRequest) : Exception(message)
{
    public OpcenterErrorCategory Category => category;
}

internal sealed class Catalog
{
    private readonly Dictionary<(string, string), Endpoint> entries = new();

    public IEnumerable<Endpoint> All => entries.Values;

    public Endpoint Get(string kind, string target) =>
        entries.GetValueOrDefault((kind, target))
        ?? throw new ToolError("Unknown SDK endpoint. Search the catalog for the exact kind and App.Name.", OpcenterErrorCategory.NotFound);

    public Endpoint? Find(string kind, string name) => entries.GetValueOrDefault((kind, name));

    public bool Contains(string kind, string name) => entries.ContainsKey((kind, name));

    public List<AssemblyScan> Scans { get; } = [];

    public Catalog(IEnumerable<Assembly> assemblies)
    {
        foreach (var assembly in assemblies.Distinct())
        {
            var scan = new AssemblyScan(assembly);
            Scans.Add(scan);
            var count = entries.Count;
            if (assembly == typeof(OpcenterSdk).Assembly)
            {
                foreach (var type in assembly.GetExportedTypes())
                {
                    if (type.ContainsGenericParameters) continue;
                    if (type.IsAbstract && type.IsSealed) ScanSdkSets(type);
                    else if (!type.IsAbstract && Discover(type) is { } endpoint) Add(endpoint);
                }
            }
            else PluginScanner.Scan(assembly, scan, Discover, Add);
            if (entries.Count == count && scan.Issues.Count == 0)
                throw new InvalidOperationException(
                    $"No public Opcenter contracts found in '{assembly.Location}'. Check [OpcenterApp] and SDK base types.");
        }
    }

    // Only the SDK's static App properties are invoked. Never call project getters.
    private void ScanSdkSets(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Static | BindingFlags.Public))
        {
            var set = property.PropertyType;
            if (!set.IsGenericType || set.GetGenericTypeDefinition() != typeof(ODataEntitySet<>))
                continue;

            var value = property.GetValue(null)!;
            var app = (string)set.GetProperty("App")!.GetValue(value)!;
            var name = (string)set.GetProperty("Name")!.GetValue(value)!;
            Add(new Endpoint("entity", app, name, null, set.GenericTypeArguments[0]));
        }
    }

    private static Endpoint? Discover(Type type)
    {
        for (var parent = type.BaseType; parent != null; parent = parent.BaseType)
        {
            if (!parent.IsGenericType || parent.GenericTypeArguments[0] != type) continue;
            var def = parent.GetGenericTypeDefinition();
            var entity = def == typeof(Entity<>) || def == typeof(QueryableEntity<>);
            var adapter = def == typeof(AppCommandBase<,,>) ? typeof(Command<,,>) :
                def == typeof(ReadingFunctionBase<,,>) ? typeof(ReadingFunction<,,>) : null;
            if (!entity && adapter == null) continue;
            if (type.GetCustomAttribute<OpcenterAppAttribute>() is not { } route) return null;
            if (entity) return new Endpoint("entity", route.Name, route.EntitySet ?? type.Name, null, type);
            return (Endpoint)Activator.CreateInstance(adapter!.MakeGenericType(parent.GenericTypeArguments), route.Name)!;
        }
        return null;
    }

    private void Add(Endpoint endpoint)
    {
        var key = (endpoint.Kind, endpoint.Target);
        if (entries.TryAdd(key, endpoint)) return;
        var previous = entries[key];
        if (previous.Definition != endpoint.Definition || previous.Input != endpoint.Input || previous.Output != endpoint.Output)
            throw new InvalidOperationException($"Ambiguous Opcenter {endpoint.Kind} '{endpoint.Target}': " +
                $"{previous.Definition.AssemblyQualifiedName} and {endpoint.Definition.AssemblyQualifiedName}.");
    }
}

internal class Endpoint(string kind, string app, string name, Type? input, Type output, Type? definition = null)
{
    public string Kind => kind;

    public string App => app;

    public string Name => name;

    public string Target => $"{app}.{name}";

    public Type? Input => input;

    public Type Output => output;

    public Type Definition => definition ?? output;

    public string? Summary => Contract.Summary(Definition);

    public virtual async Task<object> Read(object? request, PageQuery query, CancellationToken ct) =>
        query.Result(await OpcenterSdk.QueryAsync<JsonElement>(app, name, query.Encode(), ct));

    public virtual Task<CommandResponse> Send(object request, CancellationToken ct) =>
        throw new InvalidOperationException();
}

internal sealed class ReadingFunction<T, TIn, TOut>(string app)
    : Endpoint("function", app, typeof(T).Name, typeof(TIn), typeof(TOut), typeof(T))
    where T : ReadingFunctionBase<T, TIn, TOut> where TIn : class
{
    public override async Task<object> Read(object? request, PageQuery query, CancellationToken ct) =>
        query.Result(await ReadingFunctionBase<T, TIn, TOut>.QueryAsync((TIn)request!, query.Encode(), ct));
}

internal sealed class Command<T, TIn, TOut>(string app)
    : Endpoint("command", app, typeof(T).Name, typeof(TIn), typeof(TOut), typeof(T))
    where T : AppCommandBase<T, TIn, TOut> where TIn : class where TOut : CommandResponse
{
    public override async Task<CommandResponse> Send(object request, CancellationToken ct) =>
        await OpcenterSdk.InvokeAsync(AppCommandBase<T, TIn, TOut>.Endpoint, (TIn)request, ct);
}
