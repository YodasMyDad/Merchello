namespace Merchello.Core.Auditing.Models;

/// <summary>
/// Marks a property as excluded from automated change detection by <c>IAuditChangeDetector</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class NotAuditedAttribute : Attribute
{
}
