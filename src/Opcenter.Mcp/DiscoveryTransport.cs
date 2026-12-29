using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace Opcenter.Mcp;

// The SDK owns discovery, parsing and contract caching. Keep only HTTP validators
// for scheduled polls, scoped to this transport and the exact document URI.
internal sealed class DiscoveryTransport(HttpMessageHandler inner, DiscoverySettings settings) : DelegatingHandler(inner)
{
    private sealed record Document(byte[] Data, EntityTagHeaderValue? ETag, DateTimeOffset? Modified);
    private readonly ConcurrentDictionary<Uri, Document> documents = new();
    private readonly AsyncLocal<bool> polling = new();

    public async Task<T> Poll<T>(bool conditional, Func<Task<T>> request)
    {
        var previous = polling.Value;
        polling.Value = conditional;
        try { return await request(); }
        finally { polling.Value = previous; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        bool api = uri.AbsolutePath.EndsWith("/$openapi", StringComparison.Ordinal);
        if (request.Method != HttpMethod.Get || !(api || uri.AbsolutePath.EndsWith("/$metadata", StringComparison.Ordinal)))
        {
            var response = await base.SendAsync(request, ct);
            try
            {
                await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024);
                return response;
            }
            catch { response.Dispose(); throw; }
        }

        if (api && !settings.LoadOpenApi) return new(HttpStatusCode.NotFound);
        if (api && settings.OpenApiPath == "$openapi" && uri.AbsolutePath.EndsWith("/odata/$openapi", StringComparison.Ordinal))
            request.RequestUri = uri = new Uri(uri, "../$openapi");

        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        Document? prior = null;
        if (polling.Value && documents.TryGetValue(uri, out prior))
        {
            if (prior.ETag != null) request.Headers.IfNoneMatch.Add(prior.ETag);
            else request.Headers.IfModifiedSince = prior.Modified;
        }
        var reply = await base.SendAsync(request, ct);
        if (reply.StatusCode == HttpStatusCode.NotModified && prior != null)
        {
            reply.Dispose();
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(prior.Data), RequestMessage = request };
        }
        try
        {
            if (reply.IsSuccessStatusCode && (reply.Headers.ETag != null || reply.Content.Headers.LastModified != null))
            {
                await reply.Content.LoadIntoBufferAsync(api ? 32 * 1024 * 1024 : 4 * 1024 * 1024);
                documents[uri] = new(await reply.Content.ReadAsByteArrayAsync(ct), reply.Headers.ETag, reply.Content.Headers.LastModified);
            }
            else documents.TryRemove(uri, out _);
            return reply;
        }
        catch { reply.Dispose(); throw; }
    }
}
