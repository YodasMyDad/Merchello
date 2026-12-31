namespace Merchello.Core.Shared.Models;

/// <summary>
/// Store identity and contact information used across checkout, emails, and documents.
/// Set in the Backoffice under Merchello, Store Settings. The values under "Merchello:Store" in appsettings.json are only the
/// first ones: they are not used once the store settings are saved.
/// </summary>
public class StoreSettings
{
    /// <summary>
    /// Store/company name displayed in checkout, emails, and invoices.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Store contact email address (used as default from address for emails).
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// Store phone number displayed in checkout and email footers.
    /// </summary>
    public string? Phone { get; set; }

    /// <summary>
    /// Optional Umbraco media key for the store logo (used for server-side PDF branding).
    /// </summary>
    public Guid? LogoMediaKey { get; set; }

    /// <summary>
    /// URL to the store logo displayed in checkout header and emails.
    /// </summary>
    public string? LogoUrl { get; set; }

    /// <summary>
    /// Store website base URL (e.g., "https://store.example.com").
    /// Used for generating download links and email links.
    /// </summary>
    public string? WebsiteUrl { get; set; }

    /// <summary>
    /// Store physical address displayed on invoices, statements, and email footers.
    /// Can include multiple lines separated by newlines.
    /// </summary>
    public string? Address { get; set; }

    /// <summary>
    /// Optional VAT / GST / Tax registration number displayed on PDF invoices and quotes.
    /// </summary>
    public string? TaxRegistrationNumber { get; set; }

    /// <summary>
    /// Optional configurable footer notes displayed on PDF invoices, packing slips, and quotes.
    /// </summary>
    public string? DocumentFooterNotes { get; set; }

    /// <summary>
    /// URL to the terms and conditions page.
    /// </summary>
    public string? TermsUrl { get; set; }

    /// <summary>
    /// URL to the privacy policy page.
    /// </summary>
    public string? PrivacyUrl { get; set; }

    /// <summary>
    /// URL to the refund policy page.
    /// </summary>
    public string? RefundPolicyUrl { get; set; }

    /// <summary>
    /// URL to the shipping policy page.
    /// </summary>
    public string? ShippingPolicyUrl { get; set; }
}
