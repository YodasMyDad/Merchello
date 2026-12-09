namespace Merchello.Core.Email.Models;

/// <summary>
/// Information about an available email template from the host site or built-in package.
/// </summary>
public class EmailTemplateInfo
{
    /// <summary>
    /// Relative path to the template (e.g., "OrderConfirmation.cshtml").
    /// </summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// Full file system path or compiled virtual path to the template.
    /// </summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>
    /// Display name derived from file name (e.g., "Order Confirmation").
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// When the template file was last modified (UTC).
    /// </summary>
    public DateTime LastModified { get; set; }

    /// <summary>
    /// Origin of the template: "BuiltIn", "SiteOverride", or "SiteCustom".
    /// </summary>
    public string Source { get; set; } = "SiteCustom";

    /// <summary>
    /// True when a host site template under /Views/Emails/ overrides a built-in Merchello template.
    /// </summary>
    public bool IsHostOverride { get; set; }

    /// <summary>
    /// Short name of the notification model type declared by the template (e.g., "InvoiceSavedNotification").
    /// </summary>
    public string? ModelTypeName { get; set; }

    /// <summary>
    /// Topics whose notification type matches this template's <c>EmailModel&lt;TNotification&gt;</c>.
    /// Empty when the template model could not be determined or accepts an arbitrary model.
    /// </summary>
    public List<string> CompatibleTopics { get; set; } = [];
}
