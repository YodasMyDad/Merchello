using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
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

            var oldStr = FormatValue(oldVal);
            var newStr = FormatValue(newVal);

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

    private static string? FormatValue(object? value)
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
            _ => SerializeComplex(value)
        };

        return formatted.Length <= MaxFormattedLength ? formatted : formatted[..MaxFormattedLength];
    }

    private static string SerializeComplex(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value, CompactJsonOptions);
        }
        catch
        {
            return value.ToString() ?? string.Empty;
        }
    }
}
