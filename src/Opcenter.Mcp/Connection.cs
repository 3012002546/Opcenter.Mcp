namespace Opcenter.Mcp;

internal sealed record Connection(string Server, string Plant, string User, string Directory)
{
    public bool Enabled => Server.Length > 0;

    public bool Demo { get; init; }

    public string Mode => Demo ? "Demo" : Enabled ? "Live" : "Offline";
}
