using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace Factory.Demo;

// The complete HTTP boundary of the demo. No request is forwarded to a real OP server.
internal sealed class DemoOpcenterHandler : HttpMessageHandler
{
    private const string Root = "/sit-svc/Application/Factory/odata/";
    internal const string Metadata = @"<edmx:Edmx Version='4.0' xmlns:edmx='http://docs.oasis-open.org/odata/ns/edmx'>
  <edmx:DataServices>
    <Schema Namespace='Factory' xmlns='http://docs.oasis-open.org/odata/ns/edm'>
      <EntityType Name='Row' Abstract='true'>
        <Key><PropertyRef Name='Id'/></Key>
        <Property Name='Id' Type='Edm.Guid' Nullable='false'/>
      </EntityType>
      <EntityType Name='FactoryOrder' BaseType='Factory.Row'>
        <Property Name='AId' Type='Edm.Guid' Nullable='false'/>
        <Property Name='EntityType' Type='Edm.String'/>
        <Property Name='NId' Type='Edm.String' MaxLength='64'/>
        <Property Name='IsConfirmed' Type='Edm.Boolean' Nullable='false'/>
      </EntityType>
      <EntityType Name='OrderView' BaseType='Factory.Row'>
        <Property Name='NId' Type='Edm.String'/>
      </EntityType>
      <ComplexType Name='OrderReference'><Property Name='NId' Type='Edm.String' Nullable='false'/></ComplexType>
      <ComplexType Name='FindRequest'><Property Name='Prefix' Type='Edm.String' Nullable='false'/></ComplexType>
      <ComplexType Name='ConfirmRequest'><Property Name='Order' Type='Factory.OrderReference' Nullable='false'/></ComplexType>
      <Function Name='FindOrders'>
        <Parameter Name='function' Type='Factory.FindRequest' Nullable='false'/>
        <ReturnType Type='Collection(Factory.OrderView)'/>
      </Function>
      <Action Name='ConfirmOrder'><Parameter Name='command' Type='Factory.ConfirmRequest' Nullable='false'/></Action>
      <EntityContainer Name='App'>
        <ActionImport Name='ConfirmOrder' Action='Factory.ConfirmOrder'/>
        <FunctionImport Name='FindOrders' Function='Factory.FindOrders'/>
        <EntitySet Name='Orders' EntityType='Factory.FactoryOrder'/>
        <EntitySet Name='OrderView' EntityType='Factory.OrderView'/>
      </EntityContainer>
    </Schema>
  </edmx:DataServices>
</edmx:Edmx>";
    internal const string OpenApi = @"{
      ""openapi"":""3.0.3"",
      ""info"":{""title"":""Factory Demo"",""version"":""1""},
      ""paths"":{
        ""/Factory/odata/ConfirmOrder"":{""post"":{
          ""requestBody"":{""required"":true,""content"":{""application/json"":{""schema"":{""$ref"":""#/components/schemas/Request""}}}},
          ""responses"":{""200"":{""description"":""Command result"",""content"":{""application/json"":{""schema"":{""type"":""object"",""properties"":{""Succeeded"":{""type"":""boolean""}}}}}}}
        }},
        ""/FindOrders(function=@x)"":{""get"":{""responses"":{""200"":{""description"":""Orders""}}}}
      },
      ""components"":{""schemas"":{
        ""Request"":{""type"":""object"",""properties"":{""command"":{""type"":""object"",""required"":[""Order""],""properties"":{
          ""Order"":{""$ref"":""#/components/schemas/Order""}
        }}}},
        ""Order"":{""type"":""object"",""required"":[""NId""],""properties"":{""NId"":{""type"":""string"",""maxLength"":64}}}
      }}
    }";
    private static readonly JsonSerializerOptions Json = new();
    private readonly ConcurrentDictionary<string, bool> orders = new(StringComparer.Ordinal)
    {
        ["WO-1001"] = false,
        ["WO-1002"] = false,
        ["MO-2001"] = false
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        if (request.Method == HttpMethod.Get)
        {
            if (uri.AbsolutePath == Root + "$metadata")
                return new(HttpStatusCode.OK) { Content = new StringContent(Metadata, System.Text.Encoding.UTF8, "application/xml") };
            if (uri.AbsolutePath == Root + "$openapi")
                return new(HttpStatusCode.OK) { Content = new StringContent(OpenApi, System.Text.Encoding.UTF8, "application/json") };
            if (uri.AbsolutePath == Root + "Orders") return Read(uri, null);
            if (uri.AbsolutePath == Root + "OrderView") return Read(uri, null, view: true);
            if (uri.AbsolutePath == Root + "FindOrders(function=@x)")
            {
                var parameters = HttpUtility.ParseQueryString(uri.Query)["@x"];
                if (parameters == null) return new(HttpStatusCode.BadRequest);
                using var input = JsonDocument.Parse(parameters);
                if (input.RootElement.TryGetProperty("Prefix", out var field) && field.GetString() is { } prefix)
                    return Read(uri, prefix, view: true);
                return new(HttpStatusCode.BadRequest);
            }
        }

        if (request.Method == HttpMethod.Post && uri.AbsolutePath == Root + "ConfirmOrder")
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            var id = body.GetProperty("command").GetProperty("Order").GetProperty("NId").GetString();
            if (string.IsNullOrWhiteSpace(id) || !orders.ContainsKey(id)) return Rejected(404);
            ct.ThrowIfCancellationRequested();
            // Only one concurrent confirmation can change an unconfirmed order.
            return orders.TryUpdate(id, true, false) ? Ok(new { Succeeded = true }) : Rejected(409);
        }
        return new(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Read(Uri uri, string? prefix, bool view = false)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        var select = (query["$select"] ?? "NId").Split(',');
        if (select.Any(f => f != "NId" && (view || f != "IsConfirmed")))
            return new(HttpStatusCode.BadRequest);

        var rows = orders.ToArray().AsEnumerable();
        if (prefix != null)
            rows = rows.Where(o => o.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        // Only the example expressions are supported. Never return unfiltered data for an unknown filter.
        var filter = query["$filter"]?.Trim() ?? "";
        if (filter.Length > 0)
        {
            var equal = Regex.Match(filter, @"^NId\s+eq\s+'([A-Za-z0-9-]+)'$");
            var starts = Regex.Match(filter, @"^startswith\(NId,\s*'([A-Za-z0-9-]+)'\)$");
            if (equal.Success) rows = rows.Where(o => o.Key == equal.Groups[1].Value);
            else if (starts.Success) rows = rows.Where(o => o.Key.StartsWith(starts.Groups[1].Value, StringComparison.Ordinal));
            else return new(HttpStatusCode.BadRequest);
        }

        var orderBy = query["$orderby"] ?? "";
        if (orderBy is not ("" or "NId" or "NId asc" or "NId desc") ||
            !int.TryParse(query["$skip"] ?? "0", out var skip) || !int.TryParse(query["$top"], out var top))
            return new(HttpStatusCode.BadRequest);

        var sorted = orderBy == "NId desc" ? rows.OrderByDescending(o => o.Key, StringComparer.Ordinal)
            : rows.OrderBy(o => o.Key, StringComparer.Ordinal);
        var page = sorted.Skip(skip).Take(top).Select(o => select.ToDictionary(
            field => field, field => field == "NId" ? (object)o.Key : o.Value));
        var payload = new Dictionary<string, object> { ["value"] = page };
        if (query["$count"] == "true") payload["@odata.count"] = rows.Count();
        return Ok(payload);
    }

    private static HttpResponseMessage Rejected(int code) => Ok(new { Succeeded = false, Error = new { ErrorCode = code } });

    private static HttpResponseMessage Ok(object value) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: Json) };
}
