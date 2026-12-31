using Merchello.Core.Customers.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for getting or creating a customer by email.
/// </summary>
public class GetOrCreateCustomerParameters
{
    private bool _acceptsMarketing;
    private bool _acceptsMarketingAssigned;
    private bool? _updateMarketingPreferenceOverride;

    /// <summary>
    /// The customer's email address (required).
    /// </summary>
    public required string Email { get; set; }

    /// <summary>
    /// Optional billing address for new customers.
    /// </summary>
    public Address? BillingAddress { get; set; }

    /// <summary>
    /// Set to false when the billing address was typed by somebody who did not sign in. The name is then not copied to a
    /// customer who has an account, because it may be another person's.
    /// </summary>
    public bool IsFromAccountHolder { get; set; } = true;

    /// <summary>
    /// Whether the customer accepts marketing communications.
    /// Explicitly assigning this property enables updating an existing customer's preference
    /// (both opt-in and opt-out) unless <see cref="UpdateMarketingPreference"/> is explicitly set to <c>false</c>.
    /// </summary>
    public bool AcceptsMarketing
    {
        get => _acceptsMarketing;
        set
        {
            _acceptsMarketing = value;
            _acceptsMarketingAssigned = true;
        }
    }

    /// <summary>
    /// Controls whether <see cref="AcceptsMarketing"/> should update an existing customer's marketing preference.
    /// Defaults to <c>true</c> when <see cref="AcceptsMarketing"/> was explicitly assigned and <c>false</c> when omitted.
    /// Set explicitly to override regardless of property assignment order.
    /// </summary>
    public bool UpdateMarketingPreference
    {
        get => _updateMarketingPreferenceOverride ?? _acceptsMarketingAssigned;
        set => _updateMarketingPreferenceOverride = value;
    }

    /// <summary>
    /// Optional audit source for marketing consent changes (e.g., "checkout", "express_checkout").
    /// </summary>
    public string? MarketingConsentSource { get; set; }

    /// <summary>
    /// Optional explicit marketing opt-in level.
    /// </summary>
    public MarketingOptInLevel? MarketingOptInLevel { get; set; }

    /// <summary>
    /// When true and the store has <c>RequireMarketingDoubleOptIn</c> enabled, opting in sets
    /// <see cref="Models.MarketingOptInLevel.PendingConfirmation"/> and triggers a confirmation email
    /// instead of immediately setting <see cref="Customer.AcceptsMarketing"/> to <c>true</c>.
    /// </summary>
    public bool HonorDoubleOptIn { get; set; }
}
