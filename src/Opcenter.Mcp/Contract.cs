using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using System.Xml.Linq;

namespace Opcenter.Mcp;

internal static class Contract
{
    private static readonly ConditionalWeakTable<Assembly, Dictionary<string, string>> Documentation = new();

    private static Dictionary<string, string> Docs(Assembly assembly) => Documentation.GetValue(assembly, source =>
    {
        var file = string.IsNullOrEmpty(source.Location)
            ? Path.Combine(AppContext.BaseDirectory, $"{source.GetName().Name}.xml")
            : Path.ChangeExtension(source.Location, ".xml");
        var docs = new Dictionary<string, string>();
        if (!File.Exists(file)) return docs;
        foreach (var member in XDocument.Load(file).Descendants("member"))
        {
            if ((string?)member.Attribute("name") is not { } name || member.Element("summary") is not { } summary)
                continue;
            if (name.StartsWith("T:") || name.StartsWith("P:"))
                docs[name] = string.Join(" ", summary.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        return docs;
    });

    public static string? Summary(Type type) =>
        Docs(type.Assembly).GetValueOrDefault($"T:{type.FullName?.Replace('+', '.')}");

    public static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.CjkUnifiedIdeographs,
            UnicodeRanges.CjkSymbolsandPunctuation, UnicodeRanges.HalfwidthandFullwidthForms),
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string Name(PropertyInfo p) => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name;

    public static Dictionary<string, PropertyInfo> Fields(Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.GetMethod is not null && p.GetIndexParameters().Length == 0 &&
                p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .ToDictionary(Name);

    // Reflection binds property and constructor signatures lazily. Resolve the DTO
    // graph before publishing a tool target, without constructing application objects.
    public static void CheckDependencies(Type root, bool input)
    {
        var visited = new HashSet<Type>();
        Visit(root);

        void Visit(Type type)
        {
            if (!visited.Add(type)) return;
            if (type.HasElementType) { Visit(type.GetElementType()!); return; }
            foreach (var argument in type.GenericTypeArguments) Visit(argument);
            if (type.IsConstructedGenericType && !visited.Add(type.GetGenericTypeDefinition())) return;
            if (type.IsEnum || type.Assembly == typeof(string).Assembly ||
                type.Assembly == typeof(JsonElement).Assembly) return;
            foreach (var property in Fields(type).Values) Visit(property.PropertyType);
            if (input)
                foreach (var ctor in type.GetConstructors())
                    foreach (var parameter in ctor.GetParameters()) Visit(parameter.ParameterType);
        }
    }

    // SDK constructor names sometimes omit underscores, e.g. ConfigurationAppDomain_Id.
    private static (ConstructorInfo Constructor, Dictionary<string, ParameterInfo> Parameters) ConstructorOf(Type type)
    {
        var constructors = type.GetConstructors();
        var ctor = constructors.SingleOrDefault(c => c.IsDefined(typeof(JsonConstructorAttribute)))
            ?? constructors.Single();
        var fields = Fields(type).Values;
        var map = new Dictionary<string, ParameterInfo>();
        foreach (var p in ctor.GetParameters())
        {
            var field = fields.SingleOrDefault(f => string.Equals(f.Name, p.Name, StringComparison.OrdinalIgnoreCase))
                ?? fields.Single(f => string.Equals(f.Name.Replace("_", ""), p.Name, StringComparison.OrdinalIgnoreCase));
            map.Add(Name(field), p);
        }
        return (ctor, map);
    }

    public static object Bind(Type type, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || parameters.GetRawText().Length > 16384)
            throw new ToolError("parameters must be a JSON object of at most 16384 characters.");

        var (ctor, args) = ConstructorOf(type);
        var fields = Fields(type);
        var values = new Dictionary<string, object?>();
        foreach (var item in parameters.EnumerateObject())
        {
            if (!fields.TryGetValue(item.Name, out var field) || values.ContainsKey(item.Name))
                throw new ToolError("Unknown or repeated parameter. Check exact field names with opcenter_describe.");
            try
            {
                values.Add(item.Name, item.Value.Deserialize(field.PropertyType, Json));
            }
            catch (JsonException)
            {
                throw new ToolError($"Invalid value or nested fields for {item.Name}.");
            }
        }

        var arguments = new object?[args.Count];
        foreach (var (key, p) in args)
        {
            if (!values.Remove(key, out var value) && p.IsOptional) value = p.DefaultValue;
            if (value is null && !p.IsOptional) throw new ToolError($"Missing required parameter {key}.");
            arguments[p.Position] = value;
        }

        var request = ctor.Invoke(arguments);
        foreach (var (key, value) in values)
        {
            if (fields[key].SetMethod is not { IsPublic: true })
                throw new ToolError($"Field {key} is read-only.");
            fields[key].SetValue(request, value);
        }
        return request;
    }

    public static object Describe(Type type, bool request, bool comments = true, int depth = 0)
    {
        var args = request && depth == 0 ? ConstructorOf(type).Parameters : null;
        return Fields(type).Select(f => new
        {
            name = f.Key,
            type = TypeName(f.Value.PropertyType),
            comment = comments ? Docs(f.Value.Module.Assembly).GetValueOrDefault(
                $"P:{f.Value.DeclaringType?.FullName?.Replace('+', '.')}.{f.Value.Name}") : null,
            required = args == null ? (bool?)null : args.GetValueOrDefault(f.Key)?.IsOptional == false,
            fields = request && depth < 3 ? NestedFields(f.Value.PropertyType, depth + 1, comments) : null
        });
    }

    private static object? NestedFields(Type type, int depth, bool comments)
    {
        if (type.IsArray) type = type.GetElementType()!;
        while (type.IsGenericType && type.GenericTypeArguments.Length == 1) type = type.GenericTypeArguments[0];
        return type.IsClass && type.Assembly != typeof(string).Assembly && type != typeof(JsonDocument)
            ? Describe(type, true, comments, depth) : null;
    }

    private static string TypeName(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying) return TypeName(underlying) + "?";
        if (type.IsEnum) return string.Join(" | ", Enum.GetNames(type));
        if (type.IsArray) return TypeName(type.GetElementType()!) + "[]";
        if (type.IsGenericType) return $"{type.Name.Split('`')[0]}<{string.Join(",", type.GenericTypeArguments.Select(TypeName))}>";
        return type.Name;
    }
}
