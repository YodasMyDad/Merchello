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

        string? changesJson = parameters.ChangesJson;
        if (parameters.Changes is { Count: > 0 })
        {
            var sanitizedChanges = parameters.Changes
                .Select(c => IsSensitiveFieldName(c.FieldName, opts.SensitiveFields)
                    ? new FieldChange(
                        c.FieldName,
                        c.OldValue != null ? RedactedValue : null,
                        c.NewValue != null ? RedactedValue : null)
                    : c)
                .ToList();
            changesJson = JsonSerializer.Serialize(sanitizedChanges, ChangesJsonOptions);

            if (string.IsNullOrEmpty(fieldName) && sanitizedChanges.Count == 1)
            {
                fieldName = Truncate(sanitizedChanges[0].FieldName, 100);
                oldValue = Truncate(sanitizedChanges[0].OldValue, 4000);
                newValue = Truncate(sanitizedChanges[0].NewValue, 4000);
            }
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
                    : value;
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

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
