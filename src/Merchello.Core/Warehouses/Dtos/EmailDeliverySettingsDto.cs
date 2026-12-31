namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Email delivery settings for a supplier.
/// </summary>
public class EmailDeliverySettingsDto
{
    /// <summary>
    /// Override email address for order notifications.
    /// </summary>
    public string? RecipientEmail { get; set; }

    /// <summary>
    /// Optional CC addresses for order emails.
    /// </summary>
    public List<string>? CcAddresses { get; set; }

    /// <summary>
    /// Optional subject template for supplier order emails.
    /// Supports {OrderNumber}, {SupplierName}, {OrderId}, {Date}, and {Date:&lt;format&gt;}.
    /// </summary>
    public string? SubjectTemplate { get; set; }

    /// <summary>
    /// When true, attaches the order CSV to supplier order emails.
    /// </summary>
    public bool AttachCsv { get; set; }

    /// <summary>
    /// When true (requires AttachCsv), sends a minimal plain-text body with the CSV attachment only.
    /// </summary>
    public bool UseEmptyBody { get; set; }
}
