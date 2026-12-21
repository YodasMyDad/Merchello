using System.Collections;
using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Auditing.Factories;

/// <summary>
/// Factory for creating <see cref="AuditTrailEntry"/> records with sensitive-field redaction,
/// IP/User-Agent privacy controls, and column-length safety.
/// </summary>
public class AuditTrailEntryFactory
{
    public const string RedactedValue = "[REDACTED]";

    private static readonly JsonSerializerOptions ChangesJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly IOptionsMonitor<AuditTrailOptions>? _optionsMonitor;
    private readonly AuditTrailOptions _fallbackOptions;

    public AuditTrailEntryFactory()
        : this(options: null, optionsMonitor: null)
    {
    }

    public AuditTrailEntryFactory(IOptions<AuditTrailOptions>? options)
        : this(options, optionsMonitor: null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public AuditTrailEntryFactory(
        IOptions<AuditTrailOptions>? options,
        IOptionsMonitor<AuditTrailOptions>? optionsMonitor)
    {
        _optionsMonitor = optionsMonitor;
        _fallbackOptions = options?.Value ?? new AuditTrailOptions();
    }

    public AuditTrailEntry Create(CreateAuditTrailEntryParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var opts = _optionsMonitor?.CurrentValue ?? _fallbackOptions;
        var fieldName = Truncate(parameters.FieldName, 100);
        var isSensitiveField = IsSensitiveFieldName(fieldName, opts.SensitiveFields);

        var oldValue = isSensitiveField && parameters.OldValue != null
            ? RedactedValue
            : Truncate(parameters.OldValue, 4000);
        var newValue = isSensitiveField && parameters.NewValue != null
            ? RedactedValue
            : Truncate(parameters.NewValue, 4000);

        string? changesJson = null;
        if (parameters.Changes is { Count: > 0 })
        {
            var sanitizedChanges = parameters.Changes
                .Select(c => SanitizeFieldChange(c, opts.SensitiveFields))
                .ToList();
            changesJson = JsonSerializer.Serialize(sanitizedChanges, ChangesJsonOptions);

            if (string.IsNullOrEmpty(fieldName) && sanitizedChanges.Count == 1)
            {
                fieldName = Truncate(sanitizedChanges[0].FieldName, 100);
                oldValue = Truncate(sanitizedChanges[0].OldValue, 4000);
                newValue = Truncate(sanitizedChanges[0].NewValue, 4000);
            }
        }
        else if (!string.IsNullOrWhiteSpace(parameters.ChangesJson))
        {
            changesJson = SanitizePreSerializedChangesJson(parameters.ChangesJson, opts.SensitiveFields);
        }

        Dictionary<string, object> extendedData = [];
        if (parameters.ExtendedData is { Count: > 0 })
        {
            foreach (var (key, value) in parameters.ExtendedData)
            {
                if (value == null)
                {
                    continue;
                }

                extendedData[key] = IsSensitiveFieldName(key, opts.SensitiveFields)
                    ? RedactedValue
                    : SanitizeExtendedValue(value, opts.SensitiveFields);
            }
        }

        return new AuditTrailEntry
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = parameters.StoreId.HasValue && parameters.StoreId.Value != Guid.Empty
                ? parameters.StoreId.Value
                : null,
            EntityType = Truncate(parameters.EntityType, 100) ?? string.Empty,
            EntityId = parameters.EntityId,
            EntityReference = Truncate(parameters.EntityReference, 100),
            Action = parameters.Action,
            ActionDescription = Truncate(parameters.ActionDescription, 500),
            FieldName = fieldName,
            OldValue = oldValue,
            NewValue = newValue,
            ChangesJson = changesJson,
            UserId = parameters.UserId,
            UserName = Truncate(parameters.UserName, 255),
            UserEmail = Truncate(parameters.UserEmail, 255),
            IpAddress = opts.IncludeIpAddress ? Truncate(parameters.IpAddress, 45) : null,
            UserAgent = opts.IncludeUserAgent ? Truncate(parameters.UserAgent, 500) : null,
            CorrelationId = parameters.CorrelationId,
            Source = Truncate(parameters.Source, 50),
            ParentEntityId = parameters.ParentEntityId,
            ParentEntityType = Truncate(parameters.ParentEntityType, 100),
            DateCreated = DateTime.UtcNow,
            ExtendedData = extendedData
        };
    }

    internal static bool IsSensitiveFieldName(string? fieldName, string[]? sensitiveFields)
    {
        if (string.IsNullOrWhiteSpace(fieldName) || sensitiveFields == null || sensitiveFields.Length == 0)
        {
            return false;
        }

        foreach (var sensitive in sensitiveFields)
        {
            if (string.IsNullOrWhiteSpace(sensitive))
            {
                continue;
            }

            if (fieldName.Contains(sensitive.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static FieldChange SanitizeFieldChange(FieldChange change, string[]? sensitiveFields)
    {
        var fieldName = Truncate(change.FieldName, 100) ?? string.Empty;
        if (IsSensitiveFieldName(fieldName, sensitiveFields))
        {
            return new FieldChange(
                fieldName,
                change.OldValue != null ? RedactedValue : null,
                change.NewValue != null ? RedactedValue : null);
        }

        return new FieldChange(
            fieldName,
            Truncate(change.OldValue, 4000),
            Truncate(change.NewValue, 4000));
    }

    private static string? SanitizePreSerializedChangesJson(string rawJson, string[]? sensitiveFields)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<List<FieldChange>>(rawJson, ChangesJsonOptions);
            if (parsed == null)
            {
                return RedactedValue;
            }

            if (parsed.Count == 0)
            {
                return "[]";
            }

            // Reject unrecognized JSON object arrays that bound no FieldChange properties (fail closed)
            if (parsed.All(c => string.IsNullOrWhiteSpace(c.FieldName) && c.OldValue == null && c.NewValue == null))
            {
                return RedactedValue;
            }

            var sanitized = parsed.Select(c => SanitizeFieldChange(c, sensitiveFields)).ToList();
            return JsonSerializer.Serialize(sanitized, ChangesJsonOptions);
        }
        catch (JsonException)
        {
            // Fail closed on malformed or non-standard JSON so raw unredacted secrets are never persisted.
            return RedactedValue;
        }
    }

    private static bool IsSafePrimitive(object value) =>
        value is bool or byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal or Guid or DateTime or DateTimeOffset or TimeSpan or Enum;

    private static object SanitizeExtendedValue(object value, string[]? sensitiveFields, int depth = 0)
    {
        if (value is string str)
        {
            return Truncate(str, 2000) ?? string.Empty;
        }

        if (IsSafePrimitive(value))
        {
            return value;
        }

        if (depth >= 4)
        {
            if (value is JsonElement deepElement)
            {
                return deepElement.ValueKind switch
                {
                    JsonValueKind.String => Truncate(deepElement.GetString(), 2000) ?? string.Empty,
                    JsonValueKind.Number => deepElement.TryGetInt64(out var l) ? l : (deepElement.TryGetDecimal(out var d) ? d : deepElement.GetDouble()),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => "[Truncated]"
                };
            }

            return "[Truncated]";
        }

        if (value is IDictionary<string, object> dict)
        {
            var sanitized = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (k, v) in dict)
            {
                if (v == null)
                {
                    continue;
                }

                sanitized[k] = IsSensitiveFieldName(k, sensitiveFields)
                    ? RedactedValue
                    : SanitizeExtendedValue(v, sensitiveFields, depth + 1);
            }

            return sanitized;
        }

        if (value is IDictionary rawDict)
        {
            var sanitized = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in rawDict)
            {
                var k = entry.Key?.ToString();
                if (string.IsNullOrEmpty(k) || entry.Value == null)
                {
                    continue;
                }

                sanitized[k] = IsSensitiveFieldName(k, sensitiveFields)
                    ? RedactedValue
                    : SanitizeExtendedValue(entry.Value, sensitiveFields, depth + 1);
            }

            return sanitized;
        }

        if (value is JsonElement jsonElement)
        {
            return SanitizeJsonElement(jsonElement, sensitiveFields, depth + 1) ?? string.Empty;
        }

        if (value is IEnumerable enumerable)
        {
            var list = new List<object>();
            foreach (var item in enumerable)
            {
                if (item != null)
                {
                    list.Add(SanitizeExtendedValue(item, sensitiveFields, depth + 1));
                }
            }

            return list;
        }

        return value;
    }

    private static object? SanitizeJsonElement(JsonElement element, string[]? sensitiveFields, int depth)
    {
        if (depth >= 5)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => Truncate(element.GetString(), 2000),
                JsonValueKind.Number => element.TryGetInt64(out var l) ? l : (element.TryGetDecimal(out var d) ? d : element.GetDouble()),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => "[Truncated]"
            };
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        continue;
                    }

                    obj[prop.Name] = IsSensitiveFieldName(prop.Name, sensitiveFields)
                        ? RedactedValue
                        : (SanitizeJsonElement(prop.Value, sensitiveFields, depth + 1) ?? string.Empty);
                }

                return obj;

            case JsonValueKind.Array:
                var list = new List<object>();
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        continue;
                    }

                    var sanitizedItem = SanitizeJsonElement(item, sensitiveFields, depth + 1);
                    if (sanitizedItem != null)
                    {
                        list.Add(sanitizedItem);
                    }
                }

                return list;

            case JsonValueKind.String:
                return Truncate(element.GetString(), 2000);

            case JsonValueKind.Number:
                return element.TryGetInt64(out var l) ? l : (element.TryGetDecimal(out var d) ? d : element.GetDouble());

            case JsonValueKind.True:
                return true;

            case JsonValueKind.False:
                return false;

            default:
                return null;
        }
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
