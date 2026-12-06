namespace Merchello.Core.Protocols;

/// <summary>
/// Well-known UCP buyer consent purpose and segment reverse-DNS identifiers (v2026-08-25).
/// </summary>
public static class UcpConsentPurposeNames
{
    public const string Marketing = "dev.ucp.consent.marketing";
    public const string MarketingEmail = "dev.ucp.consent.marketing.email";
    public const string MarketingSms = "dev.ucp.consent.marketing.sms";
    public const string Analytics = "dev.ucp.consent.analytics";
    public const string Preferences = "dev.ucp.consent.preferences";
    public const string SaleOrSharing = "dev.ucp.consent.sale_or_sharing";
}
