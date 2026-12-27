using System.Reflection;
using System.Runtime.Loader;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

// Each project may carry private dependencies. All projects must share the host's SDK
// so generic base types, route attributes and the configured connection have one identity.
internal sealed class ContractLoader(string file) : AssemblyLoadContext(Path.GetFileName(file))
{
    private static readonly Assembly Sdk = typeof(OpcenterSdk).Assembly;
    private readonly AssemblyDependencyResolver resolver = new(file);

    public static IEnumerable<Assembly> LoadContracts(string root, bool includeStandard, string[] files)
    {
        if (includeStandard) yield return Sdk;
        if (!includeStandard && files.Length == 0)
            throw new InvalidOperationException("Enable standard contracts or configure Mcp:Assemblies.");

        var plugins = Path.GetFullPath(Path.Combine(root, "plugins")) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var relative in files)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
                !relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Mcp:Assemblies requires relative plugins/*.dll paths.");
            var path = Path.GetFullPath(relative, root);
            if (!path.StartsWith(plugins, comparison))
                throw new InvalidOperationException($"Contract path must stay under plugins/: {relative}");
            if (!seen.Add(path)) continue;
            if (!File.Exists(path)) throw new FileNotFoundException($"Missing contract DLL: {relative}", path);
            for (var part = path; part != null && part.Length >= plugins.Length - 1; part = Path.GetDirectoryName(part))
                if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException($"Contract path cannot contain links: {relative}");

            if (AssemblyName.GetAssemblyName(path).Name == Sdk.GetName().Name)
                throw new InvalidOperationException("Use Mcp:IncludeStandardContracts for Opcenter.Sdk.");
            yield return new ContractLoader(path).LoadFromAssemblyPath(path);
        }
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name == Sdk.GetName().Name) return Sdk;
        if (name.Name == typeof(System.Text.Json.JsonElement).Assembly.GetName().Name)
            return typeof(System.Text.Json.JsonElement).Assembly;
        var path = resolver.ResolveAssemblyToPath(name);
        if (path == null)
        {
            // A plain class library may be deployed without a .deps.json.
            path = Path.Combine(Path.GetDirectoryName(file)!, name.Name + ".dll");
            if (!File.Exists(path)) return null;
        }
        return LoadFromAssemblyPath(path);
    }
}
