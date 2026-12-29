using Microsoft.AspNetCore.Http;
using Xunit;

namespace Opcenter.Mcp.Tests;

public sealed class HttpEndpointTests
{
    [Theory]
    [InlineData("http://localhost", "http://localhost")]
    [InlineData("http://192.168.1.25:8080/", "http://192.168.1.25:8080")]
    [InlineData("https://op.example.com/", "https://op.example.com")]
    public void AcceptsOpcenterHostAndOptionalPort(string server, string expected) =>
        Assert.Equal(expected, HttpEndpoints.OpcenterServer(server));

    [Theory]
    [InlineData(null)]
    [InlineData("op.example.com")]
    [InlineData("ftp://op.example.com")]
    [InlineData("https://op.example.com/sit-svc/")]
    [InlineData("http://user:pw@localhost")]
    [InlineData("http://localhost?plant=1")]
    [InlineData("http://localhost#section")]
    public void RejectsInvalidOpcenterAddress(string? server) =>
        Assert.Throws<InvalidOperationException>(() => HttpEndpoints.OpcenterServer(server));

    [Theory]
    [InlineData("http", "192.168.1.25:5066", null, true)]
    [InlineData("http", "192.168.1.25:5066", "http://192.168.1.25:5066", true)]
    [InlineData("http", "localhost:5066", "http://localhost:5066", true)]
    [InlineData("https", "mcp.example.com:8443", "https://MCP.example.com:8443", true)]
    [InlineData("https", "mcp.example.com:443", "https://mcp.example.com", true)]
    [InlineData("http", "localhost:5066", "http://localhost:8080", false)]
    [InlineData("https", "mcp.example.com", "http://mcp.example.com", false)]
    [InlineData("https", "mcp.example.com", "https://other.example.com", false)]
    [InlineData("https", "mcp.example.com", "null", false)]
    [InlineData("https", "mcp.example.com", "https://mcp.example.com/path", false)]
    public void ChecksBrowserOriginAgainstActualSiteBinding(string scheme, string host, string? origin, bool expected)
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = scheme;
        request.Host = new HostString(host);
        if (origin != null) request.Headers.Origin = origin;
        Assert.Equal(expected, HttpEndpoints.IsSameOrigin(request));
    }

    [Fact]
    public void RejectsMultipleOrigins()
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = "http";
        request.Host = new HostString("localhost", 5066);
        request.Headers.Origin = new[] { "http://localhost:5066", "http://other.example.com" };
        Assert.False(HttpEndpoints.IsSameOrigin(request));
    }
}
