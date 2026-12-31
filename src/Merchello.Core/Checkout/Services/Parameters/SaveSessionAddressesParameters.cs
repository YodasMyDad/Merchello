using Merchello.Core.Locality.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for saving billing and shipping addresses to the checkout session.
/// </summary>
public class SaveSessionAddressesParameters
{
    /// <summary>
    /// The basket ID.
    /// </summary>
    public required Guid BasketId { get; init; }

    /// <summary>
    /// The billing address.
    /// </summary>
    public required Address Billing { get; init; }

    /// <summary>
    /// The shipping address (null if same as billing).
    /// </summary>
    public Address? Shipping { get; init; }

    /// <summary>
    /// Whether shipping address is the same as billing.
    /// </summary>
    public bool SameAsBilling { get; init; }

    /// <summary>
    /// Whether the customer accepts marketing communications.
    /// </summary>
    public bool AcceptsMarketing { get; init; }

    /// <summary>
    /// When true, preserves the checkout session's existing <c>AcceptsMarketing</c> and
    /// <c>HasExplicitMarketingPreference</c> values instead of overwriting them with <see cref="AcceptsMarketing"/>.
    /// Used when saving addresses from express checkout or cart recovery where no marketing choice was submitted.
    /// </summary>
    public bool PreserveExistingMarketingPreference { get; init; }

    /// <summary>
    /// Optional explicit flag indicating whether <see cref="AcceptsMarketing"/> came from a user-visible choice.
    /// Defaults to <c>true</c> when <see cref="PreserveExistingMarketingPreference"/> is <c>false</c>.
    /// </summary>
    public bool? HasExplicitMarketingPreference { get; init; }

    /// <summary>
    /// Optional audit source for marketing consent (e.g., "checkout", "express_checkout", "ucp").
    /// </summary>
    public string? MarketingConsentSource { get; init; }

    /// <summary>
    /// When true and the checkout session is in local pickup mode, preserves the session's
    /// pickup warehouse shipping address and pickup selection while syncing customer contact fields.
    /// </summary>
    public bool PreservePickupShippingAddress { get; init; }

    /// <summary>
    /// The email address that the details came with. Empty when the addresses have it. Without a value the session keeps what
    /// it knows.
    /// </summary>
    public string? DetailsEmail { get; init; }
}
