using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Auditing.Services;

/// <summary>
/// Singleton reflection-based change detector that computes field-level diffs between entity snapshots.
/// Skips <see cref="NotAuditedAttribute"/> properties and non-string collection navigations, and masks
/// sensitive fields per <see cref="AuditTrailOptions.SensitiveFields"/>.
/// </summary>
public class AuditChangeDetector(IOptionsMonitor<AuditTrailOptions>? optionsMonitor = null) : IAuditChangeDetector
{
    private const int MaxFormattedLength = 1000;
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> AuditablePropertiesCache = new();
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public IReadOnlyList<FieldChange> DetectChanges<T>(T? original, T? current) where T : class =>
        DetectChanges(original, current, typeof(T));

    public IReadOnlyList<FieldChange> DetectChanges(object? original, object? current, Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        if (original == null && current == null)
        {
            return [];
        }

        var options = optionsMonitor?.CurrentValue ?? new AuditTrailOptions();
        var properties = AuditablePropertiesCache.GetOrAdd(entityType, GetAuditableProperties);
        var changes = new List<FieldChange>();

        foreach (var prop in properties)
        {
            var oldVal = original != null ? prop.GetValue(original) : null;
            var newVal = current != null ? prop.GetValue(current) : null;

            var oldStr = FormatValue(oldVal, options.SensitiveFields);
            var newStr = FormatValue(newVal, options.SensitiveFields);

            if (string.Equals(oldStr, newStr, StringComparison.Ordinal))
            {
                continue;
            }

            if (AuditTrailEntryFactory.IsSensitiveFieldName(prop.Name, options.SensitiveFields))
            {
                oldStr = oldStr != null ? AuditTrailEntryFactory.RedactedValue : null;
                newStr = newStr != null ? AuditTrailEntryFactory.RedactedValue : null;
            }

            changes.Add(new FieldChange(prop.Name, oldStr, newStr));
        }

        return changes;
    }

    private static PropertyInfo[] GetAuditableProperties(Type type)
    {
        return type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p =>
                p.CanRead &&
                p.CanWrite &&
                p.GetIndexParameters().Length == 0 &&
                p.GetCustomAttribute<NotAuditedAttribute>(inherit: true) == null &&
                !IsExcludedNavigationType(p.PropertyType))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsExcludedNavigationType(Type propertyType)
    {
        if (propertyType == typeof(string) || propertyType == typeof(byte[]))
        {
            return false;
        }

        return typeof(IEnumerable).IsAssignableFrom(propertyType);
    }

    private static string? FormatValue(object? value, string[]? sensitiveFields)
    {
        if (value == null)
        {
            return null;
        }

        string formatted = value switch
        {
            string s => s,
            DateTime dt => dt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)
                : dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            decimal d => d.ToString("F2", CultureInfo.InvariantCulture),
            double dbl => dbl.ToString("G", CultureInfo.InvariantCulture),
            float flt => flt.ToString("G", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            Guid g => g.ToString("D"),
            Enum e => e.ToString(),
            byte[] bytes => $"[{bytes.Length} bytes]",
            IFormattable formattable when value.GetType().IsPrimitive => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => SerializeComplex(value, sensitiveFields)
        };

        return formatted.Length <= MaxFormattedLength ? formatted : formatted[..MaxFormattedLength];
    }

    private static string SerializeComplex(object value, string[]? sensitiveFields)
    {
        try
        {
            var node = JsonSerializer.SerializeToNode(value, CompactJsonOptions);
            if (node == null)
            {
                return string.Empty;
            }

            RedactSensitiveJsonNode(node, sensitiveFields, depth: 0);
            return node.ToJsonString(CompactJsonOptions);
        }
        catch
        {
            // Fail closed rather than emitting value.ToString() which could expose nested secrets.
            return AuditTrailEntryFactory.RedactedValue;
        }
    }

    private static void RedactSensitiveJsonNode(JsonNode? node, string[]? sensitiveFields, int depth)
    {
        if (node == null || sensitiveFields == null || sensitiveFields.Length == 0 || depth > 8)
        {
            return;
        }

        if (node is JsonObject obj)
        {
            var keys = obj.Select(kvp => kvp.Key).ToList();
            foreach (var key in keys)
            {
                var child = obj[key];
                if (child == null)
                {
                    continue;
                }

                if (AuditTrailEntryFactory.IsSensitiveFieldName(key, sensitiveFields))
                {
                    obj[key] = JsonValue.Create(AuditTrailEntryFactory.RedactedValue);
                }
                else
                {
                    RedactSensitiveJsonNode(child, sensitiveFields, depth + 1);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                RedactSensitiveJsonNode(item, sensitiveFields, depth + 1);
            }
        }
    }
}
