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
    public static string Compute(DraftOrder draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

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

        var orderedItems = (draft.LineItems ?? [])
            .OrderBy(li => li.SortOrder)
            .ThenBy(li => li.Id);

        foreach (var item in orderedItems)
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

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    public static bool BasketMatchesDraftQuote(Basket basket, DraftOrder draft)
    {
        ArgumentNullException.ThrowIfNull(basket);
        ArgumentNullException.ThrowIfNull(draft);

        var protectedData = basket.GetProtectedExtendedData();
        var expectedRevision = Compute(draft);
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderQuoteRevision, out var basketRevision) &&
            !string.IsNullOrWhiteSpace(basketRevision))
        {
            if (!string.Equals(basketRevision.Trim(), expectedRevision, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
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
            if (bItem.Quantity != dItem.Quantity ||
                bItem.ProductId != dItem.ProductId ||
                bItem.IsTaxable != dItem.IsTaxable ||
                bItem.TaxRate != dItem.TaxRate)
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
