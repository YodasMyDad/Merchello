using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Customers.Factories;

/// <summary>
/// Factory for creating Customer instances.
/// </summary>
public class CustomerFactory
{
    /// <summary>
    /// Creates a new Customer from an email address (minimal creation during checkout).
    /// </summary>
    /// <param name="email">Customer email address.</param>
    /// <param name="billingAddress">Optional billing address to extract name from.</param>
    /// <param name="acceptsMarketing">Whether the customer accepts marketing communications.</param>
    public Customer CreateFromEmail(string email, Address? billingAddress = null, bool acceptsMarketing = false)
        => CreateFromEmail(
            email,
            billingAddress,
            acceptsMarketing,
            marketingConsentSource: null,
            marketingOptInLevel: null,
            recordMarketingTimestamp: acceptsMarketing);

    /// <summary>
    /// Creates a new Customer from an email address with explicit GDPR marketing consent metadata.
    /// </summary>
    public Customer CreateFromEmail(
        string email,
        Address? billingAddress,
        bool acceptsMarketing,
        string? marketingConsentSource,
        MarketingOptInLevel? marketingOptInLevel,
        bool recordMarketingTimestamp)
    {
        var now = DateTime.UtcNow;
        var resolvedOptInLevel = marketingOptInLevel ?? (acceptsMarketing
            ? MarketingOptInLevel.SingleOptIn
            : MarketingOptInLevel.Unknown);
        var normalizedSource = NormalizeConsentSource(marketingConsentSource);

        return new Customer
        {
            Id = GuidExtensions.NewSequentialGuid,
            Email = email.Trim().ToLowerInvariant(),
            FirstName = ExtractFirstName(billingAddress?.Name),
            LastName = ExtractLastName(billingAddress?.Name),
            AcceptsMarketing = acceptsMarketing,
            AcceptsMarketingUpdatedAtUtc = recordMarketingTimestamp || resolvedOptInLevel != MarketingOptInLevel.Unknown
                ? now
                : null,
            MarketingConsentSource = recordMarketingTimestamp || resolvedOptInLevel != MarketingOptInLevel.Unknown
                ? normalizedSource
                : null,
            MarketingOptInLevel = resolvedOptInLevel,
            DateCreated = now,
            DateUpdated = now
        };
    }

    /// <summary>
    /// Creates a new Customer from explicit parameters.
    /// </summary>
    public Customer Create(CreateCustomerParameters parameters)
    {
        var now = DateTime.UtcNow;
        var resolvedOptInLevel = parameters.MarketingOptInLevel ?? (parameters.AcceptsMarketing
            ? MarketingOptInLevel.SingleOptIn
            : MarketingOptInLevel.Unknown);
        var hasConsentMetadata = parameters.AcceptsMarketing ||
                                 resolvedOptInLevel != MarketingOptInLevel.Unknown ||
                                 !string.IsNullOrWhiteSpace(parameters.MarketingConsentSource);

        var customer = new Customer
        {
            Id = GuidExtensions.NewSequentialGuid,
            Email = parameters.Email.Trim().ToLowerInvariant(),
            MemberKey = parameters.MemberKey,
            FirstName = string.IsNullOrWhiteSpace(parameters.FirstName) ? null : parameters.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(parameters.LastName) ? null : parameters.LastName.Trim(),
            Phone = string.IsNullOrWhiteSpace(parameters.Phone) ? null : parameters.Phone.Trim(),
            Notes = string.IsNullOrWhiteSpace(parameters.Notes) ? null : parameters.Notes.Trim(),
            TaxExempt = parameters.TaxExempt,
            TaxExemptionNumber = string.IsNullOrWhiteSpace(parameters.TaxExemptionNumber)
                ? null
                : parameters.TaxExemptionNumber.Trim(),
            PreferredCulture = NormalizePreferredCulture(parameters.PreferredCulture),
            IsFlagged = parameters.IsFlagged,
            AcceptsMarketing = parameters.AcceptsMarketing,
            AcceptsMarketingUpdatedAtUtc = hasConsentMetadata ? now : null,
            MarketingConsentSource = hasConsentMetadata
                ? NormalizeConsentSource(parameters.MarketingConsentSource)
                : null,
            MarketingOptInLevel = resolvedOptInLevel,
            HasAccountTerms = parameters.HasAccountTerms,
            PaymentTermsDays = parameters.PaymentTermsDays,
            CreditLimit = parameters.CreditLimit,
            DateCreated = now,
            DateUpdated = now
        };

        if (parameters.Tags is { Count: > 0 })
        {
            var normalizedTags = parameters.Tags
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            customer.SetTags(normalizedTags);
        }

        return customer;
    }

    /// <summary>
    /// Creates a new Customer record during historical data import.
    /// </summary>
    public Customer CreateForImport(ImportCustomerCreationParameters parameters)
    {
        var createdAtUtc = parameters.DateCreatedUtc ?? DateTime.UtcNow;
        var resolvedOptInLevel = parameters.MarketingOptInLevel ?? (parameters.AcceptsMarketing
            ? MarketingOptInLevel.SingleOptIn
            : MarketingOptInLevel.Unknown);
        var hasConsentMetadata = parameters.AcceptsMarketing ||
                                 parameters.AcceptsMarketingUpdatedAtUtc.HasValue ||
                                 !string.IsNullOrWhiteSpace(parameters.MarketingConsentSource) ||
                                 resolvedOptInLevel != MarketingOptInLevel.Unknown;

        var customer = new Customer
        {
            Id = GuidExtensions.NewSequentialGuid,
            Email = parameters.Email.Trim().ToLowerInvariant(),
            FirstName = parameters.FirstName,
            LastName = parameters.LastName,
            Phone = parameters.Phone,
            Notes = parameters.Notes,
            TaxExempt = parameters.TaxExempt,
            TaxExemptionNumber = string.IsNullOrWhiteSpace(parameters.TaxExemptionNumber)
                ? null
                : parameters.TaxExemptionNumber.Trim(),
            PreferredCulture = NormalizePreferredCulture(parameters.PreferredCulture),
            AcceptsMarketing = parameters.AcceptsMarketing,
            AcceptsMarketingUpdatedAtUtc = hasConsentMetadata
                ? parameters.AcceptsMarketingUpdatedAtUtc ?? createdAtUtc
                : null,
            MarketingConsentSource = hasConsentMetadata
                ? NormalizeConsentSource(parameters.MarketingConsentSource ?? Constants.MarketingConsentSources.Import)
                : null,
            MarketingOptInLevel = resolvedOptInLevel,
            IsFlagged = parameters.IsFlagged,
            DateCreated = createdAtUtc,
            DateUpdated = parameters.DateUpdatedUtc ?? createdAtUtc,
            ExtendedData = parameters.ExtendedData != null
                ? new Dictionary<string, object>(parameters.ExtendedData, StringComparer.OrdinalIgnoreCase)
                : []
        };

        if (parameters.Tags is { Count: > 0 })
        {
            customer.SetTags(parameters.Tags);
        }

        return customer;
    }

    /// <summary>
    /// The person on an order that is kept with somebody else's customer record. For messages about the order, never to
    /// be saved: the id is that of the record.
    /// </summary>
    public Customer CreateBuyerOnOrder(Guid customerId, Address? billingAddress) => new()
    {
        Id = customerId,
        Email = billingAddress?.Email?.Trim() ?? string.Empty,
        FirstName = ExtractFirstName(billingAddress?.Name),
        LastName = ExtractLastName(billingAddress?.Name),
        Phone = billingAddress?.Phone
    };

    private static string? NormalizeConsentSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        var trimmed = source.Trim();
        return trimmed.Length > 100 ? trimmed[..100] : trimmed;
    }

    private static string? NormalizePreferredCulture(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return null;
        }

        var trimmed = culture.Trim();
        return trimmed.Length > 20 ? trimmed[..20] : trimmed;
    }

    private static string? ExtractFirstName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        var parts = fullName.Trim().Split(' ', 2);
        return parts.Length > 0 ? parts[0] : null;
    }

    private static string? ExtractLastName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        var parts = fullName.Trim().Split(' ', 2);
        return parts.Length > 1 ? parts[1] : null;
    }
}
