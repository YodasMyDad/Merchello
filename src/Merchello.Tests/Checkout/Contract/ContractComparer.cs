using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Merchello.Tests.Checkout.Contract;

/// <summary>
/// Compares a TypeScript type with the C# type on the other side of the request, property by property.
/// </summary>
internal sealed partial class ContractComparer(TypeScriptSource client)
{
    // Fields of the client's own error envelope. fetchJson fills them in when the server does not send them.
    private static readonly string[] ClientEnvelopes = ["ApiResultBase", "ApiFailureInfo"];

    private readonly HashSet<(string, Type, bool)> _compared = [];

    public List<string> Problems { get; } = [];

    /// <summary>Every property the client reads must be one the server sends, with the same kind of value.</summary>
    public void CompareResponse(string typeScriptType, Type serverType, string path) => Compare(typeScriptType, serverType, path, isRequest: false);

    /// <summary>
    /// Every property the client sends must be one the server reads, and the client must send every property the
    /// server requires.
    /// </summary>
    public void CompareRequest(string typeScriptType, Type serverType, string path) => Compare(typeScriptType, serverType, path, isRequest: true);

    private void Compare(string typeScriptType, Type serverType, string path, bool isRequest, bool isStringEnum = false)
    {
        serverType = Nullable.GetUnderlyingType(serverType) ?? serverType;
        var alternatives = TypeScriptSource.SplitTopLevel(typeScriptType, "|&")
            .Select(x => Wrapper().Replace(x, "${inner}"))
            .Where(x => x is not ("null" or "undefined" or "") && !ClientEnvelopes.Contains(x))
            .ToList();
        if (alternatives.Contains("unknown") || serverType == typeof(object) || serverType == typeof(JsonElement))
        {
            return;
        }

        if (ScalarKind(serverType, isStringEnum) is { } kind)
        {
            if (!alternatives.Any(x => x == kind || (kind == "string" && x.StartsWith('"'))))
            {
                Problems.Add($"{path}: the client has '{typeScriptType}', the server has {serverType.Name} ({kind})");
            }

            return;
        }

        var objectType = alternatives.Count == 1 ? alternatives[0] : throw new NotSupportedException($"{path}: cannot compare '{typeScriptType}'");
        if (FindDictionaryValueType(serverType) is { } valueType)
        {
            if (Record().Match(objectType) is { Success: true } record)
            {
                Compare(record.Groups["value"].Value, valueType, $"{path}[key]", isRequest);
            }
            else
            {
                Problems.Add($"{path}: the client has '{typeScriptType}', the server has a dictionary");
            }
        }
        else if (FindItemType(serverType) is { } itemType)
        {
            if (objectType.EndsWith("[]", StringComparison.Ordinal))
            {
                Compare(objectType[..^2], itemType, $"{path}[]", isRequest);
            }
            else
            {
                Problems.Add($"{path}: the client has '{typeScriptType}', the server has a list");
            }
        }
        else if (GetProperties(objectType) is { } properties)
        {
            CompareObject(objectType, properties, serverType, path, isRequest);
        }
        else
        {
            Problems.Add($"{path}: the client has '{typeScriptType}', the server has the object {serverType.Name}");
        }
    }

    private void CompareObject(string typeScriptType, List<TypeScriptProperty> properties, Type serverType, string path, bool isRequest)
    {
        if (!_compared.Add((typeScriptType, serverType, isRequest)))
        {
            return;
        }

        // Reading JSON ignores case; the names the server writes do not.
        var serverProperties = serverType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => x.GetIndexParameters().Length == 0 && x.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition != JsonIgnoreCondition.Always)
            .ToDictionary(
                x => x.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(x.Name),
                isRequest ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var property in properties)
        {
            if (serverProperties.TryGetValue(property.Name, out var serverProperty))
            {
                Compare(property.Type, serverProperty.PropertyType, $"{path}.{property.Name}", isRequest, HasStringEnumConverter(serverProperty));
            }
            else
            {
                Problems.Add($"{path}.{property.Name}: {serverType.Name} has no such property");
            }
        }

        if (isRequest)
        {
            var sent = properties.Where(x => !x.IsOptional).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Problems.AddRange(serverProperties
                .Where(x => x.Value.IsDefined(typeof(RequiredMemberAttribute)) && !sent.Contains(x.Key))
                .Select(x => $"{path}.{x.Key}: {serverType.Name} requires it, but the client may leave it out"));
        }
    }

    private List<TypeScriptProperty>? GetProperties(string typeScriptType)
    {
        if (typeScriptType.StartsWith('{'))
        {
            return TypeScriptSource.ReadProperties(typeScriptType[1..^1]);
        }

        if (client.FindInterface(typeScriptType) is not { } definition)
        {
            return null;
        }

        return [.. definition.Properties, .. definition.Bases.Except(ClientEnvelopes).SelectMany(x => GetProperties(x) ?? [])];
    }

    private static string? ScalarKind(Type type, bool isStringEnum)
    {
        if (type.IsEnum)
        {
            return isStringEnum || HasStringEnumConverter(type) ? "string" : "number";
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean => "boolean",
            TypeCode.String or TypeCode.Char or TypeCode.DateTime => "string",
            TypeCode.Object => type == typeof(Guid) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan)
                ? "string"
                : null,
            _ => "number"
        };
    }

    private static bool HasStringEnumConverter(MemberInfo member) =>
        member.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType is { } converter && converter.Name.StartsWith(nameof(JsonStringEnumConverter), StringComparison.Ordinal);

    private static Type? FindDictionaryValueType(Type type) => FindGeneric(type, typeof(IDictionary<,>))?[1] ?? FindGeneric(type, typeof(IReadOnlyDictionary<,>))?[1];

    private static Type? FindItemType(Type type) => typeof(IEnumerable).IsAssignableFrom(type) ? FindGeneric(type, typeof(IEnumerable<>))?[0] : null;

    private static Type[]? FindGeneric(Type type, Type definition) => type.GetInterfaces().Append(type)
        .FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == definition)?.GetGenericArguments();

    [GeneratedRegex(@"^Partial<(?<inner>.+)>$")]
    private static partial Regex Wrapper();

    [GeneratedRegex(@"^Record<string, (?<value>.+)>$")]
    private static partial Regex Record();
}
