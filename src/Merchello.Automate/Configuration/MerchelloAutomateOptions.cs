namespace Merchello.Automate.Configuration;

/// <summary>
/// Host configuration options for Merchello's Umbraco Automate integration (<c>Merchello:Automate</c>).
/// </summary>
public sealed class MerchelloAutomateOptions
{
    public const string SectionName = "Merchello:Automate";

    /// <summary>
    /// Enables or disables bridging Merchello domain notifications into Umbraco Automate triggers.
    /// Defaults to <see langword="true"/> when <c>Umbraco.Community.Merchello.Automate</c> is installed.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Host-level safety switch governing payment-gateway money-movement actions
    /// (<c>merchello.capturePayment</c>, <c>merchello.voidAuthorization</c>, and <c>merchello.processRefund</c>).
    /// Defaults to <see langword="false"/> so automated charges and refunds are explicitly opt-in.
    /// </summary>
    public bool AllowFinancialMutations { get; set; }

    /// <summary>
    /// Upper bound on items returned by search/list actions (for example <c>merchello.searchInvoices</c>)
    /// to protect workflow run payload sizes. Clamped between 1 and 100.
    /// </summary>
    public int MaxSearchResults { get; set; } = 50;
}
