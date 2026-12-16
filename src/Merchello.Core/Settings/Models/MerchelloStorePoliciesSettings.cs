namespace Merchello.Core.Settings.Models;

public class MerchelloStorePoliciesSettings
{
    /// <summary>
    /// TipTap payload JSON (markup + blocks) for terms content.
    /// </summary>
    public string? TermsContent { get; set; }

    /// <summary>
    /// TipTap payload JSON (markup + blocks) for privacy content.
    /// </summary>
    public string? PrivacyContent { get; set; }

    /// <summary>
    /// Public URL for the store Terms &amp; Conditions page (used in checkout footer and UCP sessions).
    /// </summary>
    public string? TermsUrl { get; set; }

    /// <summary>
    /// Public URL for the store Privacy Policy page (used in checkout footer and UCP sessions).
    /// </summary>
    public string? PrivacyUrl { get; set; }

    /// <summary>
    /// Optional VAT / GST / Tax registration number displayed on PDF invoices and quotes.
    /// Stored inside the existing PoliciesJson column for zero-migration upgrade compatibility.
    /// </summary>
    public string? TaxRegistrationNumber { get; set; }

    /// <summary>
    /// Optional configurable footer notes printed on PDF invoices, packing slips, pick lists, and quotes.
    /// Stored inside the existing PoliciesJson column for zero-migration upgrade compatibility.
    /// </summary>
    public string? DocumentFooterNotes { get; set; }
}
