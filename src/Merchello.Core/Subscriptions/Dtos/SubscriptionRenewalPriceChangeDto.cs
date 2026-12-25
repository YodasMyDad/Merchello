namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// The answer (409) to a change with a new price for each renewal that was not agreed to yet. Nothing was changed. Send the request again with
/// <see cref="NewRenewalTotal"/> as the confirmed total once the customer agrees.
/// </summary>
public class SubscriptionRenewalPriceChangeDto
{
    public string Error { get; set; } = string.Empty;

    public decimal CurrentRenewalTotal { get; set; }

    public string FormattedCurrentRenewalTotal { get; set; } = string.Empty;

    public decimal NewRenewalTotal { get; set; }

    public string FormattedNewRenewalTotal { get; set; } = string.Empty;

    public string CurrencyCode { get; set; } = string.Empty;
}
