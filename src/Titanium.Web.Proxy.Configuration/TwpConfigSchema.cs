using System.Text.Json;
using System.Text.Json.Nodes;
using Titanium.Web.Proxy.Abstractions.Routing;

namespace Titanium.Web.Proxy.Configuration;

/// <summary>
///     JSON Schema for a native <c>twp.yaml</c> / <c>twp.json</c> document, reflected from the config model.
/// </summary>
public static class TwpConfigSchema
{
    private const string ObjectType = "object";
    private const string StringType = "string";
    private const string MinimumKey = "minimum";
    private const string MaximumKey = "maximum";

    public static string Generate()
    {
        var root = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "https://titaniumproxy.com/twp.schema.json",
            ["title"] = "Titanium Web Proxy configuration",
            ["type"] = ObjectType,
            ["additionalProperties"] = false,
            ["properties"] = PropertiesOf(typeof(Models.TwpConfig), []),
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
    }

    private static JsonObject PropertiesOf(Type type, HashSet<Type> stack)
    {
        var props = new JsonObject();
        foreach (var property in type.GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (property.GetMethod is null || property.GetIndexParameters().Length > 0)
                continue;
            var schema = SchemaFor(property.PropertyType, stack);
            ApplyKnownConstraints(schema, property);
            props[JsonNamingPolicy.CamelCase.ConvertName(property.Name)] = schema;
        }

        return props;
    }

    private static JsonObject SchemaFor(Type type, HashSet<Type> stack)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string))
            return new JsonObject { ["type"] = StringType };
        if (type == typeof(bool))
            return new JsonObject { ["type"] = "boolean" };
        if (type == typeof(int) || type == typeof(long) || type == typeof(short))
            return new JsonObject { ["type"] = "integer" };
        if (type == typeof(double) || type == typeof(float) || type == typeof(decimal))
            return new JsonObject { ["type"] = "number" };
        if (type.IsEnum)
            return new JsonObject { ["type"] = StringType };

        if (IsDictionary(type))
            return new JsonObject
            {
                ["type"] = ObjectType,
                ["additionalProperties"] = new JsonObject { ["type"] = StringType },
            };

        var item = ItemType(type);
        if (item is not null)
            return new JsonObject { ["type"] = "array", ["items"] = SchemaFor(item, stack) };

        if (!type.IsClass)
            return new JsonObject { ["type"] = StringType };

        if (!stack.Add(type))
            return new JsonObject { ["type"] = ObjectType };

        try
        {
            var obj = new JsonObject
            {
                ["type"] = ObjectType,
                ["additionalProperties"] = false,
            };
            if (type == typeof(Models.MasqueCredentialConfig))
            {
                obj["required"] = new JsonArray { "username", "passwordEnv" };
            }

            obj["properties"] = PropertiesOf(type, stack);
            return obj;
        }
        finally
        {
            stack.Remove(type);
        }
    }

    /// <summary>
    ///     Bounds and enums the validator enforces. Reflection only sees the CLR type, so these
    ///     are applied by declaring type and property name before the schema file is compared.
    /// </summary>
    private static void ApplyKnownConstraints(JsonObject schema, System.Reflection.PropertyInfo property)
    {
        var key = property.DeclaringType?.Name + "." + property.Name;
        ApplyTransportConstraints(schema, key);
        ApplyExtensionConstraints(schema, key);
    }

    private static void ApplyTransportConstraints(JsonObject schema, string key)
    {
        switch (key)
        {
            case "ServerConfig.LinuxTransport":
                schema["enum"] = new JsonArray { "Auto", "Epoll", "IoUring", "NetworkStream" };
                break;
            case "ServerConfig.IoUringShards":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 16;
                break;
            case "ServerConfig.IoUringBuffers":
                schema[MinimumKey] = 8;
                schema[MaximumKey] = 4096;
                break;
            case "ClusterHttpClientConfig.MaxConnectionsPerServer":
                schema["description"] =
                    "Hard cap on open upstream connections per destination, including idle pooled sockets. Waiters time out after the connect timeout with 503 and Retry-After.";
                break;
            case "ListenerConfig.ClientCertificateMode":
                schema["enum"] = new JsonArray { "none", "allow", "require" };
                break;
            case "ClusterConfig.SendProxyProtocol":
            case "ListenerConfig.SendProxyProtocol":
                schema["enum"] = new JsonArray { "none", "v2" };
                break;
            case "ListenerConfig.SessionAffinity":
                schema["enum"] = new JsonArray { "clientEndpoint" };
                break;
            case "ListenerConfig.MaxSessions":
            case "MasqueListenerConfig.MaxDatagramsPerSecond":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 1_000_000;
                break;
            case "ListenerConfig.MaxSessionsPerClient":
                schema[MinimumKey] = 1;
                break;
            case "ListenerConfig.MaxDatagramBytes":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 65507;
                break;
            case "ListenerConfig.MaxDatagramsPerSecondPerClient":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 10_000_000;
                break;
            case "ListenerConfig.SniReadTimeoutSeconds":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 60;
                break;
            case "MirrorConfig.MaxBodyBytes":
                schema[MinimumKey] = 0;
                schema[MaximumKey] = MirrorConfig.MaxAllowedBodyBytes;
                break;
            case "ResponseCompressionConfig.Level":
                schema["enum"] = new JsonArray { "fastest", "optimal", "smallestSize" };
                break;
            case "ResponseCompressionConfig.Mode":
                schema["enum"] = new JsonArray { "buffered", "streaming" };
                break;
            case "RequestDecompressionConfig.MaxDecompressedBytes":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = RequestDecompressionConfig.MaxAllowedDecompressedBytes;
                break;
            case "RequestDecompressionConfig.MaxRatio":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = RequestDecompressionConfig.MaxAllowedRatio;
                break;
            case "ResponseCompressionConfig.MinBytes":
                schema[MinimumKey] = 1;
                break;
            case "ResponseCompressionConfig.MaxBytes":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = ResponseCompressionConfig.DefaultMaxBytes;
                break;
            case "RouteConfig.Compression":
                schema["enum"] = new JsonArray { "off" };
                break;
        }
    }

    private static void ApplyExtensionConstraints(JsonObject schema, string key)
    {
        switch (key)
        {
            case "PluginConfig.FailMode":
                schema["enum"] = new JsonArray { "closed", "open" };
                break;
            case "PluginConfig.TimeoutMs":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 60_000;
                break;
            case "PluginConfig.Name":
                schema["pattern"] = "^[A-Za-z0-9._-]{1,64}$";
                break;
            case "PluginConfig.Kind":
                schema["enum"] = new JsonArray { "dotnet", "lua", "wasm" };
                schema["default"] = "dotnet";
                break;
            case "PluginConfig.VmId":
                schema["pattern"] = "^[A-Za-z0-9._-]{1,64}$";
                break;
            case "PluginLimitsConfig.MemoryMb":
            case "PluginLimitsConfig.MaxInstructions":
            case "PluginLimitsConfig.Fuel":
            case "PluginLimitsConfig.PoolSize":
            case "PluginLimitsConfig.CalloutConcurrency":
            case "PluginLimitsConfig.BufferedBodyBytes":
            case "PluginLimitsConfig.SharedDataBytes":
            case "PluginLimitsConfig.QueueBytes":
            case "PluginLimitsConfig.EpochDeadlineMs":
                schema[MinimumKey] = 1;
                break;
            case "RoutePolicyConfig.Algorithm":
                schema["enum"] = new JsonArray { "fixedWindow", "tokenBucket" };
                break;
            case "RoutePolicyConfig.Burst":
                schema[MinimumKey] = 1;
                break;
            case "RoutePolicyConfig.Key":
                schema["pattern"] = "^(client|forwardedClient|route|header:[!#$%&'*+.^_`|~0-9A-Za-z-]+|cookie:[!#$%&'*+.^_`|~0-9A-Za-z-]+)$";
                break;
            case "HeaderValueMatch.Kind":
                schema["enum"] = new JsonArray { "Exact", "Regex" };
                break;
            case "RedirectConfig.ReplacePrefixFrom":
            case "RedirectConfig.ReplacePrefixTo":
                schema["description"] =
                    "Empty (the root), or a path that starts with / and has no trailing slash, query, fragment, whitespace, or control characters. replacePrefixTo requires replacePrefixFrom, and neither may be set with path.";
                break;
            case "RoutePolicyConfig.Port":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 65535;
                break;
            case "RoutePolicyConfig.RedirectStatus":
                schema["enum"] = new JsonArray { 301, 302, 307, 308 };
                break;
            case "RoutePolicyConfig.MaxAgeSeconds":
                schema[MinimumKey] = 0;
                schema[MaximumKey] = 86_400;
                break;
            case "RoutePolicyConfig.MaxKeys":
                schema[MinimumKey] = 1000;
                schema[MaximumKey] = 10_000_000;
                break;
            case "MasqueListenerConfig.MaxBytesPerSecond":
                schema[MinimumKey] = 1;
                schema[MaximumKey] = 1_073_741_824;
                break;
            case "MasqueListenerConfig.MaxTunnels":
            case "MasqueListenerConfig.MaxTunnelsPerClient":
                schema[MinimumKey] = 1;
                break;
        }
    }

    private static bool IsDictionary(Type type) =>
        type.IsGenericType && (
            type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>) ||
            type.GetGenericTypeDefinition() == typeof(IDictionary<,>) ||
            type.GetGenericTypeDefinition() == typeof(Dictionary<,>));

    private static Type? ItemType(Type type)
    {
        if (type.IsArray)
            return type.GetElementType();
        if (!type.IsGenericType)
            return null;
        var def = type.GetGenericTypeDefinition();
        if (def == typeof(IList<>) || def == typeof(List<>) || def == typeof(IReadOnlyList<>) ||
            def == typeof(IEnumerable<>) || def == typeof(ICollection<>))
            return type.GetGenericArguments()[0];
        return null;
    }
}
