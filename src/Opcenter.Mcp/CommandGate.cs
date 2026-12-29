using System.Security.Cryptography;
using System.Text.Json;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed record Preview(Guid PreviewId, Guid RequestId, string Target, string BusinessId, string Reason,
    JsonElement Command, DateTimeOffset ExpiresUtc, bool Enabled, string? ContractVersion = null);

internal sealed record Receipt(Guid RequestId, string Outcome, int? ErrorCode, Dictionary<string, Guid> Ids,
    DateTimeOffset TimeUtc)
{
    public OpcenterFailure? Failure { get; init; }
}

internal sealed class CommandGate(Connection connection, CatalogDiscovery? discovery = null)
{
    private sealed record Pending(Preview Preview, Endpoint? Endpoint, object Request, Published? Published);

    private readonly Dictionary<Guid, Pending> pending = new();
    private readonly object sync = new();

    public async Task<Preview> PrepareAsync(Endpoint endpoint, JsonElement parameters, Guid requestId,
        string businessId, string reason, CancellationToken ct)
    {
        if (discovery == null) return Prepare(endpoint, parameters, requestId, businessId, reason);
        return await PreparePublished(endpoint.Target, parameters, requestId, businessId, reason, ct);
    }

    public async Task<Preview> PreparePublished(string target, JsonElement parameters, Guid requestId,
        string businessId, string reason, CancellationToken ct)
    {
        if (discovery == null) throw new ToolError("No live discovery. Nothing sent.");
        var cached = discovery.Loaded(target.Split('.')[0]);
        var remote = await discovery.Find("command", target, false, ct);
        JsonElement input;
        try { input = Validate(remote); }
        catch (ToolError) when (cached && discovery.RefreshOnContractMismatch)
        {
            remote = await discovery.Find("command", target, true, ct);
            input = Validate(remote);
        }

        JsonElement Validate(Published? endpoint) => endpoint == null
            ? throw new ToolError("Command is not published. Nothing sent.") : endpoint.Validate(parameters);
        return Register(null, remote, input, requestId, businessId, reason, remote!.Contract.ContractVersion);
    }

    public Preview Prepare(Endpoint endpoint, JsonElement parameters, Guid requestId, string businessId, string reason,
        string? version = null) =>
        Register(endpoint, null, Contract.Bind(endpoint.Input!, parameters), requestId, businessId, reason, version);

    private Preview Register(Endpoint? endpoint, Published? remote, object request, Guid requestId,
        string businessId, string reason, string? version)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(businessId) || businessId.Length > 128 ||
            string.IsNullOrWhiteSpace(reason) || reason.Length > 256 || businessId.Any(char.IsControl) || reason.Any(char.IsControl))
            throw new ToolError("Provide a non-empty request UUID, businessId (1–128) and reason (1–256), each on one line.");

        var command = JsonSerializer.SerializeToElement(request, Contract.Json);
        if (command.GetRawText().Length > 4096) throw new ToolError("Command too long for human review.");
        var preview = new Preview(Guid.NewGuid(), requestId, remote?.Target ?? endpoint!.Target, businessId, reason, command,
            DateTimeOffset.UtcNow.AddMinutes(5), connection.Enabled, version);

        lock (sync)
        {
            foreach (var id in pending.Where(x => x.Value.Preview.ExpiresUtc <= DateTimeOffset.UtcNow)
                         .Select(x => x.Key).ToArray()) pending.Remove(id);
            if (pending.Count >= 64) throw new ToolError("Too many active previews. Wait for expiry.");
            pending.Add(preview.PreviewId, new Pending(preview, endpoint, request, remote));
        }
        return preview;
    }

    public async Task<Receipt> Execute(Guid previewId, Func<Preview, CancellationToken, Task<bool>> confirm,
        CancellationToken ct)
    {
        Pending? item;
        lock (sync) pending.Remove(previewId, out item);
        if (item is null || item.Preview.ExpiresUtc <= DateTimeOffset.UtcNow)
            throw new ToolError("Preview expired or consumed. Preview again with the same requestId.");

        var p = item.Preview;
        if (!connection.Enabled) throw new ToolError("Command execution requires Demo or Live mode.");
        var identity = new { connection.Server, connection.Plant, connection.User, p.RequestId, p.Target, p.BusinessId, p.Reason };
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { identity, p.Command })));
        var folder = Path.Combine(connection.Directory, "commands");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, p.RequestId.ToString("N"));
        var entry = path + ".request.json";
        var result = path + ".result.json";

        Receipt Previous()
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(entry));
                if (doc.RootElement.GetProperty("fingerprint").GetString() != fingerprint)
                    throw new ToolError("RequestId conflict. Do not resubmit. Check the original request.");
                return JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(result)) ?? throw new JsonException();
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                throw new ToolError("Request pending or outcome unknown. Reconcile with Opcenter. Do not resend.");
            }
        }

        if (File.Exists(entry)) return Previous();
        if (!await confirm(p, ct)) throw new ToolError("User confirmation required. Nothing sent.");
        if (item.Published == null && discovery != null)
            throw new ToolError("Unverified preview. Nothing sent.");
        using var verified = item.Published is { Contract: var op }
            ? await discovery!.VerifyCommand(op.App, op.Name, p.ContractVersion!, ct) : null;
        ct.ThrowIfCancellationRequested();
        if (p.ExpiresUtc <= DateTimeOffset.UtcNow) throw new ToolError("Preview expired. Nothing sent.");

        // Claim the UUID across processes and persist intent before crossing the network boundary.
        try
        {
            WriteNew(entry, new { identity, fingerprint, p.ContractVersion, approvedUtc = DateTimeOffset.UtcNow });
        }
        catch (IOException) when (File.Exists(entry)) { return Previous(); }

        Receipt receipt;
        try
        {
            bool succeeded;
            int? errorCode;
            JsonElement payload;
            if (item.Published is { Contract: var command })
            {
                var response = await OpcenterSdk.CallCommandAsync(command.App, command.Name, p.Command, ct);
                succeeded = response.Succeeded;
                errorCode = response.Error?.ErrorCode;
                payload = response.ToObject<JsonElement>();
            }
            else
            {
                var response = await item.Endpoint!.Send(item.Request, ct);
                succeeded = response.Succeeded;
                errorCode = response.Error?.ErrorCode;
                payload = JsonSerializer.SerializeToElement(response, response.GetType(), Contract.Json);
            }
            var ids = payload
                .EnumerateObject().Where(f => f.Name.EndsWith("Id", StringComparison.Ordinal) &&
                    f.Value.ValueKind == JsonValueKind.String && f.Value.TryGetGuid(out _))
                .ToDictionary(f => f.Name, f => f.Value.GetGuid());
            receipt = new Receipt(p.RequestId, succeeded ? "succeeded" : "rejected",
                errorCode, ids, DateTimeOffset.UtcNow)
            {
                Failure = succeeded ? null : new(OpcenterErrorCategory.BusinessError, null,
                    "OP 拒绝了命令", "根据业务错误码核对当前状态、参数和权限。")
            };
        }
        catch (Exception ex)
        {
            // Even a cancellation can happen after the POST reached Opcenter.
            receipt = new Receipt(p.RequestId, "unknown", null, new(), DateTimeOffset.UtcNow)
            {
                Failure = OpcenterFailure.FromException(ex, cancelled: ct.IsCancellationRequested) with
                {
                    Suggestion = "命令结果未知。先核对 OP 服务端记录，禁止自动重发。"
                }
            };
        }

        try { WriteNew(result, receipt); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolError("Command attempted but receipt storage failed. Reconcile with Opcenter. Do not resend.");
        }
        return receipt;
    }

    private static void WriteNew(string path, object value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, value);
        stream.Flush(flushToDisk: true);
    }
}
