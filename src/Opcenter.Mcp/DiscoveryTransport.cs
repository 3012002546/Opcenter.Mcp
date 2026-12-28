using System.Net;
using System.Net.Http.Headers;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

// Only discovery reads are paired. Token requests, probes and ordinary SDK calls pass through unchanged.
internal sealed class DiscoveryTransport(HttpMessageHandler inner, DiscoverySettings settings) : DelegatingHandler(inner)
{
    internal sealed record Document(byte[] Data, EntityTagHeaderValue? ETag, DateTimeOffset? Modified);
    internal sealed record Documents(Document Edm, Document? Api)
    {
        public bool SameContent(Documents previous) =>
            Edm.Data.AsSpan().SequenceEqual(previous.Edm.Data) &&
            (Api == null ? previous.Api == null :
                previous.Api != null && Api.Data.AsSpan().SequenceEqual(previous.Api.Data));
    }
    private sealed class Scope(Documents? previous, bool conditional)
    {
        public Documents? Previous => previous;
        public bool Conditional => conditional;
        public Documents? Result { get; set; }
    }

    private readonly AsyncLocal<Scope?> active = new();

    public async Task<(OpcenterMetadata Model, Documents Files)> Read(
        string app, Documents? previous, bool conditional, CancellationToken ct)
    {
        var scope = new Scope(previous, conditional);
        active.Value = scope;
        try
        {
            var model = await OpcenterSdk.GetMetadataAsync(app, ct);
            return (model, scope.Result ?? throw new InvalidDataException("Discovery transport not connected."));
        }
        finally { active.Value = null; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var scope = active.Value;
        if (scope == null || request.Method != HttpMethod.Get || request.RequestUri is not { } uri ||
            !uri.AbsolutePath.EndsWith("/odata/$metadata", StringComparison.Ordinal))
            return await base.SendAsync(request, ct);

        var prior = scope.Previous;
        Condition(request, scope.Conditional ? prior?.Edm : null);
        using var response = await base.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotModified)
            return new HttpResponseMessage(response.StatusCode) { RequestMessage = request };
        var edm = await Buffer(response, scope.Conditional ? prior?.Edm : null, ct);
        Document? api = null;
        if (settings.LoadOpenApi)
        {
            // Fixed relative paths on the authenticated App only. No URL from configuration or the document is followed.
            using var companion = new HttpRequestMessage(HttpMethod.Get,
                new Uri(uri, settings.OpenApiPath == "$openapi" ? "../$openapi" : "$openapi"));
            companion.Headers.Authorization = request.Headers.Authorization;
            companion.Headers.Accept.ParseAdd("application/json");
            Condition(companion, scope.Conditional ? prior?.Api : null);
            using var reply = await base.SendAsync(companion, ct);
            if (reply.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                || prior?.Api != null || settings.RequireOpenApi)
            {
                if (!reply.IsSuccessStatusCode && reply.StatusCode != HttpStatusCode.NotModified)
                    return new HttpResponseMessage(reply.StatusCode) { RequestMessage = request };
                api = await Buffer(reply, scope.Conditional ? prior?.Api : null, ct);
            }
        }
        scope.Result = new(edm, api);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(edm.Data), RequestMessage = request };
    }

    private static void Condition(HttpRequestMessage message, Document? previous)
    {
        message.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (previous?.ETag != null) message.Headers.IfNoneMatch.Add(previous.ETag);
        else if (previous?.Modified != null) message.Headers.IfModifiedSince = previous.Modified;
    }

    private static async Task<Document> Buffer(HttpResponseMessage response, Document? previous, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotModified)
            return previous?.ETag != null || previous?.Modified != null ? previous :
                throw new InvalidDataException("Unexpected 304 without a validator.");
        const int limit = 4 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Document too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var block = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(block, ct)) > 0)
        {
            if (buffer.Length + count > limit) throw new InvalidDataException("Document too large.");
            buffer.Write(block, 0, count);
        }
        return new(buffer.ToArray(), response.Headers.ETag, response.Content.Headers.LastModified);
    }
}
