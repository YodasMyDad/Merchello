using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Extensions;

/// <summary>
/// Reads and writes the renewal terms kept with an order line or a subscription.
/// </summary>
public static class SubscriptionRenewalExtensions
{
    /// <summary>
    /// What the subscription is for. An older one kept only the name of the variant, so that gets the name of its product.
    /// Load the product with its root.
    /// </summary>
    internal static string GetFullPlanName(this Subscription subscription) =>
        subscription.Product is { } product && string.Equals(product.Name, subscription.PlanName, StringComparison.OrdinalIgnoreCase)
            ? ProductDisplayName.Combine(product.ProductRoot?.RootName, product.Name) ?? subscription.PlanName
            : subscription.PlanName;

    // A provider retries a failed renewal for some weeks, so an old one can still be paid long after a change
    internal static readonly TimeSpan ReplacedTermsRetention = TimeSpan.FromDays(90);
    private const int MaxReplacedTerms = 10;

    private static readonly string[] ShippingDetailKeys =
    [
        Constants.ExtendedDataKeys.SubscriptionWarehouseId,
        Constants.ExtendedDataKeys.SubscriptionShippingOptionId,
        Constants.ExtendedDataKeys.SubscriptionShippingProviderKey,
        Constants.ExtendedDataKeys.SubscriptionShippingServiceCode,
        Constants.ExtendedDataKeys.SubscriptionShippingServiceName,
        Constants.ExtendedDataKeys.SubscriptionShippingCost
    ];

    /// <summary>
    /// How a plan's renewals of this product are delivered. Null for a digital product.
    /// </summary>
    /// <param name="productRoot">The product.</param>
    /// <param name="isFree">Whether the plan has free delivery on renewals.</param>
    /// <param name="stripePriceId">The plan's price at Stripe.</param>
    /// <param name="payPalPlanId">The plan at PayPal.</param>
    /// <param name="subscriptionProviders">
    /// The payment providers that the shopper can subscribe with. Delivery is part of a provider's own price only when all of
    /// them have one, because an ID says nothing about what another provider charges.
    /// </param>
    public static RenewalShippingMode? GetRenewalShippingMode(
        this ProductRoot productRoot,
        bool isFree,
        string? stripePriceId,
        string? payPalPlanId,
        IReadOnlyCollection<string> subscriptionProviders)
    {
        if (productRoot.IsDigitalProduct)
        {
            return null;
        }

        if (isFree)
        {
            return RenewalShippingMode.Free;
        }

        var withOwnPrice = productRoot.GetProvidersWithOwnPrice(stripePriceId, payPalPlanId);
        return subscriptionProviders.Count > 0 &&
               subscriptionProviders.All(alias => withOwnPrice.Contains(alias, StringComparer.OrdinalIgnoreCase))
            ? RenewalShippingMode.InPlanPrice
            : RenewalShippingMode.Charged;
    }

    /// <summary>
    /// The payment providers that charge a price the merchant set there for this plan or product. Braintree always needs a
    /// plan, but the price that is sent replaces the plan's.
    /// </summary>
    internal static List<string> GetProvidersWithOwnPrice(this ProductRoot? productRoot, string? stripePriceId, string? payPalPlanId)
    {
        List<string> providers = [];
        if (!string.IsNullOrWhiteSpace(stripePriceId) || HasValue(productRoot?.ExtendedData, Constants.ExtendedDataKeys.StripePriceId))
        {
            providers.Add(Constants.PaymentProviders.Aliases.Stripe);
        }

        if (!string.IsNullOrWhiteSpace(payPalPlanId) || HasValue(productRoot?.ExtendedData, Constants.ExtendedDataKeys.PayPalPlanId))
        {
            providers.Add(Constants.PaymentProviders.Aliases.PayPal);
        }

        return providers;
    }

    /// <summary>
    /// The delivery terms the subscription was sold with, or null when it was sold before renewals charged delivery.
    /// </summary>
    public static SubscriptionRenewalShipping? GetRenewalShipping(this Subscription subscription) =>
        Read<SubscriptionRenewalShipping>(subscription.ExtendedData, Constants.ExtendedDataKeys.SubscriptionRenewalShipping);

    /// <summary>
    /// What a renewal charges for delivery. Null when it charges nothing extra. A subscription from before the delivery
    /// terms were kept only pays it when Merchello itself works out the renewal.
    /// </summary>
    public static decimal? GetRenewalShippingAmount(this Subscription subscription)
    {
        if (subscription.GetRenewalShipping() is { } terms)
        {
            return terms is { Mode: RenewalShippingMode.Charged, Amount: > 0m } ? terms.Amount : null;
        }

        var alias = subscription.PaymentProviderAlias?.Trim();
        var isManual = string.IsNullOrEmpty(alias) ||
                       string.Equals(alias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase);
        return isManual &&
               subscription.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionShippingCost, out var raw) &&
               decimal.TryParse(
                   Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture),
                   NumberStyles.Number,
                   CultureInfo.InvariantCulture,
                   out var cost)
            ? cost
            : null;
    }

    /// <summary>
    /// What each renewal charges in full, in the subscription's currency: the products and their delivery.
    /// </summary>
    public static decimal GetRenewalTotal(this Subscription subscription) =>
        (subscription.Amount * Math.Max(1, subscription.Quantity)) + (subscription.GetRenewalShippingAmount() ?? 0m);

    /// <summary>
    /// The delivery terms the shopper accepted with this order line, or null when the order is from before they existed.
    /// </summary>
    public static SubscriptionRenewalShipping? GetRenewalShipping(this LineItem lineItem) =>
        Read<SubscriptionRenewalShipping>(lineItem.ExtendedData, Constants.ExtendedDataKeys.SubscriptionRenewalShipping);

    internal static void SetRenewalShipping(this Subscription subscription, SubscriptionRenewalShipping? shipping) =>
        Write(subscription.ExtendedData, Constants.ExtendedDataKeys.SubscriptionRenewalShipping, shipping);

    internal static void SetRenewalShipping(this LineItem lineItem, SubscriptionRenewalShipping? shipping) =>
        Write(lineItem.ExtendedData, Constants.ExtendedDataKeys.SubscriptionRenewalShipping, shipping);

    /// <summary>
    /// A change that the buyer still has to approve at the payment provider.
    /// </summary>
    internal static PendingSubscriptionRenewalChange? GetPendingRenewalChange(this Subscription subscription) =>
        Read<PendingSubscriptionRenewalChange>(subscription.ExtendedData, Constants.ExtendedDataKeys.SubscriptionPendingRenewalChange);

    internal static void SetPendingRenewalChange(this Subscription subscription, PendingSubscriptionRenewalChange? change) =>
        Write(subscription.ExtendedData, Constants.ExtendedDataKeys.SubscriptionPendingRenewalChange, change);

    /// <summary>
    /// What the subscription's renewals charge for now.
    /// </summary>
    internal static SubscriptionRenewalTerms GetRenewalTerms(this Subscription subscription) => new()
    {
        Quantity = Math.Max(1, subscription.Quantity),
        UnitAmount = subscription.Amount,
        IsTaxIncluded = subscription.IsTaxIncludedInRenewal(),
        Shipping = subscription.GetRenewalShipping(),
        ShippingAddress = subscription.ShippingAddress,
        ShippingDetails = ShippingDetailKeys.ToDictionary(
            key => key,
            key => subscription.ExtendedData.TryGetValue(key, out var raw)
                ? Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture)
                : null)
    };

    /// <summary>
    /// What the renewals will charge for once a change that is still waiting goes through. Null when none is waiting.
    /// </summary>
    internal static SubscriptionRenewalTerms? GetPendingRenewalTerms(this Subscription subscription)
    {
        var current = subscription.GetRenewalTerms();
        if (subscription.GetPendingRenewalChange() is { } pending)
        {
            return GetTermsAfter(current, pending);
        }

        return subscription.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionPendingQuantity, out var raw) &&
               int.TryParse(Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture), out var quantity) &&
               quantity > 0 &&
               quantity != subscription.Quantity
            ? current with { Quantity = quantity }
            : null;
    }

    /// <summary>
    /// The changes that are no longer wanted but can still be what the provider charges, the last one first. PayPal has no
    /// documented way to end an approval link, so each of them can still be approved.
    /// </summary>
    internal static List<PendingSubscriptionRenewalChange> GetWithdrawnRenewalChanges(this Subscription subscription) =>
        Read<List<PendingSubscriptionRenewalChange>>(
            subscription.ExtendedData, Constants.ExtendedDataKeys.SubscriptionWithdrawnRenewalChanges) ?? [];

    internal static void SetWithdrawnRenewalChanges(this Subscription subscription, List<PendingSubscriptionRenewalChange> changes) =>
        Write(
            subscription.ExtendedData,
            Constants.ExtendedDataKeys.SubscriptionWithdrawnRenewalChanges,
            changes.Count == 0 ? null : changes.Take(MaxReplacedTerms).ToList());

    /// <summary>
    /// What the renewals charge for if a withdrawn change applies after all.
    /// </summary>
    internal static List<SubscriptionRenewalTerms> GetWithdrawnRenewalTerms(this Subscription subscription)
    {
        var current = subscription.GetRenewalTerms();
        return subscription.GetWithdrawnRenewalChanges()
            .Where(change => change.ConfirmedAtUtc == null)
            .Select(change => GetTermsAfter(current, change) with { ReplacedAtUtc = change.WithdrawnAtUtc })
            .ToList();
    }

    /// <summary>
    /// What the renewals charge for after a change.
    /// </summary>
    internal static SubscriptionRenewalTerms GetTermsAfter(this Subscription subscription, PendingSubscriptionRenewalChange change) =>
        GetTermsAfter(subscription.GetRenewalTerms(), change);

    private static SubscriptionRenewalTerms GetTermsAfter(SubscriptionRenewalTerms current, PendingSubscriptionRenewalChange change)
    {
        var details = new Dictionary<string, string?>(current.ShippingDetails);
        foreach (var (key, value) in change.ShippingDetails)
        {
            details[key] = value;
        }

        return current with
        {
            Quantity = change.Quantity,
            Shipping = change.ShippingAddress == null ? change.Shipping.SendTo(current.Shipping) : change.Shipping,
            ShippingAddress = change.ShippingAddress ?? current.ShippingAddress,
            ShippingDetails = details
        };
    }

    /// <summary>
    /// The same terms for the destination of others. A change of only the quantity goes wherever the subscription goes.
    /// </summary>
    internal static SubscriptionRenewalShipping? SendTo(this SubscriptionRenewalShipping? shipping, SubscriptionRenewalShipping? other) =>
        shipping != null && other != null
            ? shipping with
            {
                CountryCode = other.CountryCode,
                RegionCode = other.RegionCode,
                ProductTaxRate = other.ProductTaxRate,
                TaxRate = other.Amount > 0m ? other.TaxRate : shipping.TaxRate
            }
            : shipping;

    /// <summary>
    /// The terms that applied before the latest changes, the last one first.
    /// </summary>
    internal static List<SubscriptionRenewalTerms> GetReplacedRenewalTerms(this Subscription subscription, DateTime now) =>
        (Read<List<SubscriptionRenewalTerms>>(subscription.ExtendedData, Constants.ExtendedDataKeys.SubscriptionReplacedRenewalTerms) ?? [])
        .Where(terms => terms.ReplacedAtUtc >= now - ReplacedTermsRetention)
        .ToList();

    /// <summary>
    /// Keeps the terms from before a change when it changed what a renewal costs, and forgets the ones that are too old.
    /// </summary>
    internal static void KeepReplacedRenewalTerms(this Subscription subscription, SubscriptionRenewalTerms before, DateTime now)
    {
        var kept = subscription.GetReplacedRenewalTerms(now);
        if (!HasSamePrice(before, subscription.GetRenewalTerms()))
        {
            kept.RemoveAll(terms => HasSamePrice(terms, before));
            kept.Insert(0, before with { ReplacedAtUtc = now });
        }

        subscription.WriteReplacedRenewalTerms(kept);
    }

    /// <summary>
    /// Keeps terms that the provider may have used although it never confirmed them.
    /// </summary>
    internal static void KeepUnclearRenewalTerms(this Subscription subscription, SubscriptionRenewalTerms unclear, DateTime now)
    {
        var kept = subscription.GetReplacedRenewalTerms(now);
        kept.RemoveAll(terms => HasSamePrice(terms, unclear));
        kept.Insert(0, unclear with { ReplacedAtUtc = now });
        subscription.WriteReplacedRenewalTerms(kept);
    }

    private static void WriteReplacedRenewalTerms(this Subscription subscription, List<SubscriptionRenewalTerms> kept) =>
        Write(
            subscription.ExtendedData,
            Constants.ExtendedDataKeys.SubscriptionReplacedRenewalTerms,
            kept.Count == 0 ? null : kept.Take(MaxReplacedTerms).ToList());

    private static bool HasSamePrice(SubscriptionRenewalTerms first, SubscriptionRenewalTerms second) =>
        first.Quantity == second.Quantity &&
        first.UnitAmount == second.UnitAmount &&
        first.ShippingAmount == second.ShippingAmount;

    /// <summary>
    /// Puts other terms on a subscription that is not saved, so that everything worked out from it follows them.
    /// </summary>
    internal static void UseRenewalTerms(this Subscription subscription, SubscriptionRenewalTerms terms)
    {
        subscription.Quantity = terms.Quantity;
        subscription.Amount = terms.UnitAmount;
        subscription.ShippingAddress = terms.ShippingAddress;
        subscription.SetRenewalShipping(terms.Shipping);
        foreach (var (key, value) in terms.ShippingDetails)
        {
            if (value == null)
            {
                subscription.ExtendedData.Remove(key);
            }
            else
            {
                subscription.ExtendedData[key] = value;
            }
        }
    }

    internal static bool IsSamePostalCode(this Address address, Address other)
    {
        return string.Equals(Normalize(address.PostalCode), Normalize(other.PostalCode), StringComparison.OrdinalIgnoreCase);

        static string Normalize(string? postalCode) => (postalCode ?? string.Empty).Replace(" ", string.Empty);
    }

    internal static bool IsTaxIncludedInRenewal(this Subscription subscription) =>
        subscription.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal, out var raw) &&
        bool.TryParse(raw.UnwrapJsonElement()?.ToString(), out var isIncluded) &&
        isIncluded;

    /// <summary>
    /// Whether the price the subscription was sold for came from a tax inclusive price. Null when it was not recorded.
    /// </summary>
    internal static bool? GetOwnPricesIncludeTax(this Subscription subscription) =>
        subscription.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.LinePricesIncludeTax, out var raw) &&
        bool.TryParse(raw.UnwrapJsonElement()?.ToString(), out var value)
            ? value
            : null;

    /// <summary>
    /// Whether the provider bills product and delivery as one amount with quantity 1.
    /// </summary>
    internal static bool IsBilledAsOneAmount(this Subscription subscription) =>
        subscription.GetRenewalShipping() is { IsBilledAsOneAmount: true };

    internal static bool HasValue(Dictionary<string, object>? extendedData, string key) =>
        extendedData != null &&
        extendedData.TryGetValue(key, out var raw) &&
        !string.IsNullOrWhiteSpace(raw.UnwrapJsonElement()?.ToString());

    private static T? Read<T>(Dictionary<string, object> extendedData, string key) where T : class
    {
        if (!extendedData.TryGetValue(key, out var raw) ||
            raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Write<T>(Dictionary<string, object> extendedData, string key, T? value) where T : class
    {
        if (value == null)
        {
            extendedData.Remove(key);
        }
        else
        {
            extendedData[key] = JsonSerializer.Serialize(value);
        }
    }
}
