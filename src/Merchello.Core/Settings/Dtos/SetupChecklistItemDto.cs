namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// A single actionable item in the backoffice Getting Started checklist.
/// </summary>
public class SetupChecklistItemDto
{
    public string Key { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public bool IsCompleted { get; set; }

    public string ActionLabel { get; set; } = string.Empty;

    /// <summary>
    /// Semantic navigation target key mapped to a UmbPathPattern route on the client
    /// (e.g., "settings", "shipping", "warehouses", "providers-tax", "providers-payments", "products").
    /// </summary>
    public string ActionTarget { get; set; } = string.Empty;
}
