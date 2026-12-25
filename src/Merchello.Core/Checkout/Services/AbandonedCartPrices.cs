using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Storefront.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Gives a recovery email the prices that the checkout shows for the same basket: with tax when the shop shows tax, with
/// the add-ons in the price of their product, and with the rows that lead from the items to the total.
/// </summary>
internal static class AbandonedCartPrices
{
    public static void Apply(
        CheckoutAbandonedNotificationBase notification,
        Basket basket,
        StorefrontDisplayContext context,
        ICurrencyService currencyService)
    {
        var amounts = basket.GetDisplayAmounts(context, currencyService);
        var order = OrderCurrencyTotals.ForDisplay(basket, context, currencyService);
        var shownBasket = order?.Basket ?? basket;
        var isTaxExempt = ShippingGroupMetricsHelper.IsTaxExemptBasket(basket);
        var lineContext = (order?.Context ?? context) with
        {
            DisplayPricesIncTax = amounts.DisplayPricesIncTax,
            CatalogPricesIncludeTax = basket.GetPricesIncludeTax(context.CatalogPricesIncludeTax)
        };

        foreach (var item in notification.LineItems)
        {
            if (shownBasket.LineItems.FirstOrDefault(li => li.Id == item.Id) is not { } line)
            {
                continue;
            }

            var shownContext = lineContext.ForLine(line, basket, isTaxExempt);
            item.UnitPrice = line.GetDisplayLineItemUnitPriceWithAddons(shownBasket.LineItems, shownContext, currencyService);
            item.LineTotal = line.GetDisplayLineItemTotalWithAddons(shownBasket.LineItems, shownContext, currencyService);
            item.FormattedUnitPrice = Format(item.UnitPrice);
            item.FormattedLineTotal = Format(item.LineTotal);
        }

        notification.FormattedTotal = Format(amounts.Total);

        var withTax = amounts.DisplayPricesIncTax;
        var subTotal = withTax ? amounts.TaxInclusiveSubTotal : amounts.SubTotal;
        List<(string Label, decimal Amount)> rows =
        [
            ("Discount", -(withTax ? amounts.TaxInclusiveDiscount : amounts.Discount)),
            ("Shipping", withTax ? amounts.TaxInclusiveShipping : amounts.Shipping),
            ("Payment Fee", basket.GetDisplayPaymentFee(amounts, context, currencyService)),
            ("Tax", withTax ? 0m : amounts.Tax)
        ];

        // An extension can change the total in a way that no row names. Then only the items and the total are shown.
        notification.TotalRows = rows.Any(r => r.Amount != 0m) && subTotal + rows.Sum(r => r.Amount) == amounts.Total
            ? [new AbandonedCartTotalRow("Subtotal", Format(subTotal)), .. rows.Where(r => r.Amount != 0m).Select(r => new AbandonedCartTotalRow(r.Label, Format(r.Amount)))]
            : [];

        string Format(decimal amount) => currencyService.FormatAmount(amount, context.CurrencyCode);
    }
}
