namespace Opcenter.Mcp;

internal sealed class McpSettings
{
    public int Port { get; init; } = 5066;
    public bool IncludeStandardContracts { get; init; } = true;
    public string[] Assemblies { get; init; } = [];
    public string? AuditDirectory { get; init; }

    public Catalog LoadCatalog(string root) =>
        new(ContractLoader.LoadContracts(root, IncludeStandardContracts, Assemblies));

    public Connection Connect(string server, string user, string plant, bool demo = false)
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Opcenter.Mcp");
        var path = demo ? Path.Combine(local, "Demo") : AuditDirectory ?? local;
        if (server.Length > 0 && !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Configure an absolute Mcp:AuditDirectory.");
        return new Connection(server, plant, user, path) { Demo = demo };
    }
}
