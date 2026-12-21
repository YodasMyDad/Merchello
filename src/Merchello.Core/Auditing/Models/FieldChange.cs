namespace Merchello.Core.Auditing.Models;

/// <summary>
/// Represents a single field-level value change recorded in an <see cref="AuditTrailEntry"/>.
/// </summary>
public sealed record FieldChange(string FieldName, string? OldValue, string? NewValue);
