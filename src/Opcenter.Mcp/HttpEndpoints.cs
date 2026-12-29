namespace Opcenter.Mcp;

internal static class HttpEndpoints
{
    public static string OpcenterServer(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Opcenter:Server must be an HTTP or HTTPS origin.");

        return uri.GetLeftPart(UriPartial.Authority);
    }

    public static bool IsSameOrigin(HttpRequest request)
    {
        // Native MCP clients normally omit Origin. Browsers must use the site's own origin.
        if (!request.Headers.TryGetValue("Origin", out var origin)) return true;
        if (origin.Count != 1 || !request.Host.HasValue) return false;
        var host = request.Host;
        if (host.Port == (request.IsHttps ? 443 : 80)) host = new HostString(host.Host);
        return string.Equals(origin[0], $"{request.Scheme}://{host.ToUriComponent()}", StringComparison.OrdinalIgnoreCase);
    }
}
