using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Services.Interfaces;

/// <summary>
/// Compares before/after entity snapshots to produce field-level audit diffs while respecting
/// <see cref="NotAuditedAttribute"/> and <see cref="AuditTrailOptions.SensitiveFields"/>.
/// </summary>
public interface IAuditChangeDetector
{
    IReadOnlyList<FieldChange> DetectChanges<T>(T? original, T? current) where T : class;

    IReadOnlyList<FieldChange> DetectChanges(object? original, object? current, Type entityType);
}
