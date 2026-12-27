using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Opcenter.Sdk;

namespace Opcenter.Mcp;

internal sealed record LoadIssue(string Severity, string Type, string? Target, string Stage,
    string? Dependency, string Error, string Message);

internal sealed class AssemblyScan(Assembly source)
{
    public Assembly Source => source;
    public string Name => source.GetName().Name!;
    public List<LoadIssue> Issues { get; } = [];

    public void Report(Exception exception, string type, bool contract, string stage, string? target)
    {
        var cause = exception.GetBaseException();
        var file = cause switch
        {
            FileNotFoundException missing => missing.FileName,
            FileLoadException failed => failed.FileName,
            BadImageFormatException invalid => invalid.FileName,
            _ => null
        };
        // Never send raw loader exceptions, file paths or stack traces over HTTP.
        var name = string.IsNullOrWhiteSpace(file) ? null : Path.GetFileName(file.Split(',')[0]);
        if (name != null && !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name += ".dll";
        var action = contract ? "契约未注册。" : "已跳过，无法确定此类型是否继承 SDK 基类。";
        var advice = name == null ? "检查基类、依赖和 SDK 版本。" :
            $"如需使用，请将兼容的 {name} 放到主 DLL 旁并重启服务。";
        Issues.Add(new(contract ? "error" : "warning", type, target, stage, name, cause.GetType().Name, action + advice));
    }
}

// GetExportedTypes can fail before returning even one type. Read the public type
// definitions without binding dependencies, then resolve each metadata token separately.
internal static class PluginScanner
{
    public static void Scan(Assembly assembly, AssemblyScan scan, Func<Type, Endpoint?> discover, Action<Endpoint> register)
    {
        using var stream = File.OpenRead(assembly.Location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            if (!IsPublic(reader, definition) || definition.GetGenericParameters().Count != 0 ||
                definition.Attributes.HasFlag(TypeAttributes.Abstract)) continue;
            var sdkBase = HasSdkBase(reader, definition);
            if (sdkBase == false) continue;
            Endpoint? endpoint = null;
            var stage = "type";
            try
            {
                var type = assembly.ManifestModule.ResolveType(MetadataTokens.GetToken(handle));
                if (type.IsAbstract || type.ContainsGenericParameters) continue;
                stage = "contract";
                endpoint = discover(type);
                if (endpoint == null) continue;
                if (endpoint.Input != null)
                {
                    stage = "input";
                    Contract.CheckDependencies(endpoint.Input, input: true);
                }
                stage = "output";
                Contract.CheckDependencies(endpoint.Output, input: false);
            }
            catch (Exception e) when (e.GetBaseException() is FileNotFoundException or FileLoadException
                       or TypeLoadException or BadImageFormatException or MissingMemberException)
            {
                var contract = endpoint != null || sdkBase == true;
                scan.Report(e, FullName(reader, definition), contract, stage, endpoint?.Target);
                continue;
            }
            // Ambiguous targets are configuration errors, never recoverable load failures.
            register(endpoint);
        }
    }

    private static bool IsPublic(MetadataReader reader, TypeDefinition type) =>
        (type.Attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public => true,
            TypeAttributes.NestedPublic => IsPublic(reader, reader.GetTypeDefinition(type.GetDeclaringType())),
            _ => false
        };

    private static string FullName(MetadataReader reader, TypeDefinition type)
    {
        var parent = type.GetDeclaringType();
        var scope = parent.IsNil ? reader.GetString(type.Namespace) : FullName(reader, reader.GetTypeDefinition(parent));
        return scope.Length == 0 ? reader.GetString(type.Name) : scope + "." + reader.GetString(type.Name);
    }

    // Skip ordinary classes before loading them. A project base from another
    // assembly is unknown until reflection resolves its inheritance chain.
    private static bool? HasSdkBase(MetadataReader reader, TypeDefinition type)
    {
        for (var remaining = reader.TypeDefinitions.Count; remaining > 0; remaining--)
        {
            var parent = type.BaseType;
            if (parent.IsNil) return false;
            if (parent.Kind == HandleKind.TypeSpecification)
            {
                var signature = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance ||
                    signature.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle) return false;
                parent = signature.ReadTypeHandle();
            }
            if (parent.Kind == HandleKind.TypeDefinition)
            {
                type = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
                continue;
            }
            if (parent.Kind != HandleKind.TypeReference) return null;
            var reference = reader.GetTypeReference((TypeReferenceHandle)parent);
            var ns = reader.GetString(reference.Namespace);
            var name = reader.GetString(reference.Name);
            if (ns == "System" && name is "Object" or "Enum" or "ValueType" or "MulticastDelegate") return false;
            if (SdkBases.Any(t => t.Namespace == ns && t.Name == name)) return true;
            return null;
        }
        throw new BadImageFormatException("Cyclic base types in plugin.");
    }

    private static readonly Type[] SdkBases =
        [typeof(Entity<>), typeof(QueryableEntity<>), typeof(AppCommandBase<,,>), typeof(ReadingFunctionBase<,,>)];
}
