namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;

/// <summary>
/// Email-specific delivery settings for a supplier.
/// </summary>
public record EmailDeliverySettings
{
    /// <summary>
    /// Override email address for order notifications.
    /// Falls back to Supplier.ContactEmail if not set.
    /// </summary>
    public string? RecipientEmail { get; init; }

    /// <summary>
    /// Optional CC addresses for order emails.
    /// </summary>
    public List<string>? CcAddresses { get; init; }

    /// <summary>
    /// Optional subject template for supplier order emails.
    /// Supports placeholders: {OrderNumber}, {SupplierName}, {OrderId}, {Date}, and {Date:&lt;format&gt;}.
    /// Falls back to <see cref="SupplierDirectProviderDefaults.DefaultEmailSubjectTemplate"/> when null or whitespace.
    /// </summary>
    public string? SubjectTemplate { get; init; }

    /// <summary>
    /// When true, generates and attaches the order CSV (using the supplier's CSV settings) to the email.
    /// Defaults to false.
    /// </summary>
    public bool AttachCsv { get; init; } = false;

    /// <summary>
    /// When true (and <see cref="AttachCsv"/> is true), skips rendering the MJML HTML email template
    /// and sends a minimal plain-text email with the CSV attachment only.
    /// Defaults to false.
    /// </summary>
    public bool UseEmptyBody { get; init; } = false;
}
