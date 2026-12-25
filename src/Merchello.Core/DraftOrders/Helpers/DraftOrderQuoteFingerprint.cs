using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// Computes a deterministic commercial quote fingerprint for a <see cref="DraftOrder"/>
/// and verifies that a draft-locked <see cref="Basket"/> still matches the latest draft quote.
/// </summary>
public static class DraftOrderQuoteFingerprint
{
    /// <summary>
    /// Marks a fingerprint that covers the destination, tax groups and warehouses too. One without it comes from a payment
    /// link that was opened before the upgrade, and is compared the way it was made.
    /// </summary>
    private const string VersionPrefix = "2-";

    /// <summary>
    /// The fingerprint of everything that decides what a quote costs: its amounts, its items, and the country and region
    /// that its tax and delivery are for. Names, streets and postcodes are not part of it.
    /// </summary>
    public static string Compute(DraftOrder draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var destination = string.Join('|', new[]
        {
            draft.BillingAddress.CountryCode,
            draft.BillingAddress.CountyState?.RegionCode,
            draft.ShippingAddress.CountryCode,
            draft.ShippingAddress.CountyState?.RegionCode
        }.Select(code => (code ?? string.Empty).Trim().ToUpperInvariant()));
        var items = string.Join('|', OrderedItems(draft).Select(item => $"{item.TaxGroupId:N},{item.WarehouseId:N}"));
        return VersionPrefix + Hash($"{ComputeAmounts(draft)}\n{destination}\n{items}");
    }

    /// <summary>Whether a fingerprint that was stored earlier is still the one of this draft order.</summary>
    public static bool Matches(string? fingerprint, DraftOrder draft)
    {
        var stored = fingerprint?.Trim() ?? string.Empty;
        var current = stored.StartsWith(VersionPrefix, StringComparison.Ordinal) ? Compute(draft) : ComputeAmounts(draft);
        return string.Equals(stored, current, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The complete fingerprint until version 2.14.2.</summary>
    private static string ComputeAmounts(DraftOrder draft)
    {
        var sb = new StringBuilder(256);
        sb.Append(draft.Id.ToString("N"))
            .Append('|').Append((draft.CurrencyCode ?? string.Empty).Trim().ToUpperInvariant())
            .Append('|').Append(draft.TaxExempt ? '1' : '0')
            .Append('|').Append(draft.ShippingAmount.ToString("G29", CultureInfo.InvariantCulture))
            .Append('|').Append(draft.DiscountAmount.ToString("G29", CultureInfo.InvariantCulture))
            .Append('|').Append(draft.SubTotal.ToString("G29", CultureInfo.InvariantCulture))
            .Append('|').Append(draft.Tax.ToString("G29", CultureInfo.InvariantCulture))
            .Append('|').Append(draft.Total.ToString("G29", CultureInfo.InvariantCulture))
            .Append('|').Append(draft.SelectedShippingOptionId?.ToString("N") ?? string.Empty);

        foreach (var item in OrderedItems(draft))
        {
            sb.Append('\n')
                .Append(item.ProductId?.ToString("N") ?? string.Empty)
                .Append('|').Append(item.Sku ?? string.Empty)
                .Append('|').Append(item.Name ?? string.Empty)
                .Append('|').Append(item.Quantity.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(item.UnitPrice.ToString("G29", CultureInfo.InvariantCulture))
                .Append('|').Append(item.IsTaxable ? '1' : '0')
                .Append('|').Append(item.TaxRate.ToString("G29", CultureInfo.InvariantCulture))
                .Append('|').Append(((int)item.LineItemType).ToString(CultureInfo.InvariantCulture));
        }

        return Hash(sb.ToString());
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static IEnumerable<DraftOrderLineItem> OrderedItems(DraftOrder draft) =>
        (draft.LineItems ?? []).OrderBy(li => li.SortOrder).ThenBy(li => li.Id);

    public static bool BasketMatchesDraftQuote(Basket basket, DraftOrder draft)
    {
        ArgumentNullException.ThrowIfNull(basket);
        ArgumentNullException.ThrowIfNull(draft);

        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderQuoteRevision, out var basketRevision) &&
            !string.IsNullOrWhiteSpace(basketRevision) &&
            !Matches(basketRevision, draft))
        {
            return false;
        }

        // Always verify structural parity as defense-in-depth (and for legacy baskets predating DraftOrderQuoteRevision)
        if (!string.IsNullOrWhiteSpace(draft.CurrencyCode) &&
            !string.IsNullOrWhiteSpace(basket.Currency) &&
            !string.Equals(basket.Currency.Trim(), draft.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
            bool.TryParse(rawExempt, out var basketTaxExempt) &&
            basketTaxExempt != draft.TaxExempt)
        {
            return false;
        }

        var draftItems = (draft.LineItems ?? [])
            .OrderBy(li => li.SortOrder)
            .ToList();
        var basketItems = (basket.LineItems ?? [])
            .Where(li => li.LineItemType != LineItemType.Discount)
            .ToList();

        if (draftItems.Count != basketItems.Count)
        {
            return false;
        }

        var isSameCurrency = string.IsNullOrWhiteSpace(draft.StoreCurrencyCode) ||
            string.Equals(draft.CurrencyCode, draft.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase);

        for (var i = 0; i < draftItems.Count; i++)
        {
            var dItem = draftItems[i];
            var bItem = basketItems[i];
            // Tax is not compared: it follows the delivery address, and the revision above tells whether staff changed it
            if (bItem.Quantity != dItem.Quantity ||
                bItem.ProductId != dItem.ProductId)
            {
                return false;
            }

            if (isSameCurrency)
            {
                if (bItem.Amount != dItem.UnitPrice)
                {
                    return false;
                }
            }
            else if (bItem.PresentmentUnitPriceOverride.HasValue &&
                     bItem.PresentmentUnitPriceOverride.Value != dItem.UnitPrice)
            {
                return false;
            }
        }

        return true;
    }
}
