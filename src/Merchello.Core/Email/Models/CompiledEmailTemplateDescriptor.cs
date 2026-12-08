namespace Merchello.Core.Email.Models;

/// <summary>
/// Metadata about a compiled Razor email template discovered from application parts (such as the Merchello RCL).
/// </summary>
public class CompiledEmailTemplateDescriptor
{
    /// <summary>
    /// Relative template path within its view location (e.g., "OrderConfirmation.cshtml").
    /// </summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// Virtual path of the compiled view (e.g., "/App_Plugins/Merchello/Views/Emails/OrderConfirmation.cshtml").
    /// </summary>
    public string VirtualPath { get; set; } = string.Empty;

    /// <summary>
    /// Whether this template comes from Merchello's built-in RCL location (/App_Plugins/Merchello/Views/Emails/).
    /// </summary>
    public bool IsBuiltIn { get; set; }

    /// <summary>
    /// The notification CLR type extracted from <c>EmailModel&lt;TNotification&gt;</c>, if known.
    /// </summary>
    public Type? NotificationType { get; set; }

    /// <summary>
    /// Short name of the model notification type (e.g., "InvoiceSavedNotification").
    /// </summary>
    public string? ModelTypeName { get; set; }
}
