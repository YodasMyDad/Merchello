using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Microsoft.AspNetCore.Html;

namespace Merchello.Email.Services;

/// <summary>
/// Interface for MJML helper methods that output MJML markup.
/// </summary>
public interface IMjmlHelper
{
    IHtmlContent EmailStart(string title, string? preview = null);
    IHtmlContent EmailEnd();
    IHtmlContent Header(EmailStoreContext store);
    IHtmlContent Footer(EmailStoreContext store);
    IHtmlContent Footer(EmailStoreContext store, string? unsubscribeUrl);
    IHtmlContent Button(string text, string url, string? backgroundColor = null);
    IHtmlContent Text(string content, bool bold = false, string? fontSize = null);
    IHtmlContent Heading(string text, int level = 1);
    IHtmlContent Divider();
    IHtmlContent Spacer(int height = 20);
    IHtmlContent OrderSummary(Invoice invoice);
    IHtmlContent AddressBlock(Address? address, string? title = null);

    /// <summary>
    /// The same, without the name of the person when <paramref name="showName"/> is false: at a pickup location that is the shopper.
    /// </summary>
    IHtmlContent AddressBlock(Address? address, string? title, bool showName) => AddressBlock(address, title);

    IHtmlContent LineItemsTable(IEnumerable<LineItem> items, string? currencySymbol = null);
    IHtmlContent LineItemsTable(IEnumerable<LineItem> items, string? currencyCode, string? currencySymbol);

    /// <summary>
    /// A table of an invoice's lines, or some of them, priced the way the invoice's totals are.
    /// </summary>
    IHtmlContent InvoiceLineItemsTable(
        IEnumerable<LineItem> items,
        Invoice? invoice,
        bool hidePrices = false,
        string? culture = null) =>
        LineItemsTable(items, invoice?.CurrencyCode, invoice?.CurrencySymbol);

    IHtmlContent AbandonedCartItems(IEnumerable<AbandonedCheckoutLineItemSnapshot>? items);

    /// <summary>
    /// The items of an abandoned cart, followed by the rows that lead to its total.
    /// </summary>
    IHtmlContent AbandonedCartItems(
        IEnumerable<AbandonedCheckoutLineItemSnapshot>? items,
        IEnumerable<AbandonedCartTotalRow>? totalRows) =>
        AbandonedCartItems(items);

    IHtmlContent UpsellSuggestions(MerchelloNotification notification);
}
