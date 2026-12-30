using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Extensions;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Accounting.Factories;

/// <summary>
/// Factory for creating Invoice instances.
/// </summary>
public class InvoiceFactory(ICurrencyService currencyService)
{
    /// <summary>
    /// Creates an invoice from a basket during checkout.
    /// </summary>
    /// <param name="basket">The basket to create an invoice from.</param>
    /// <param name="invoiceNumber">The invoice number to assign.</param>
    /// <param name="billingAddress">The billing address.</param>
    /// <param name="shippingAddress">The shipping address.</param>
    /// <param name="presentmentCurrency">The presentment currency code.</param>
    /// <param name="storeCurrency">The store currency code.</param>
    /// <param name="customerId">The customer ID.</param>
    /// <param name="source">Optional source tracking information. Defaults to web checkout if not provided.</param>
    /// <param name="hasAccountTerms">Whether the customer has account terms enabled.</param>
    /// <param name="paymentTermsDays">Payment terms in days (e.g., 30 for Net 30).</param>
    /// <param name="purchaseOrder">Optional purchase order number captured during checkout.</param>
    public Invoice CreateFromBasket(
        Basket basket,
        string invoiceNumber,
        Address billingAddress,
        Address shippingAddress,
        string presentmentCurrency,
        string storeCurrency,
        Guid customerId,
        InvoiceSource? source = null,
        bool hasAccountTerms = false,
        int? paymentTermsDays = null,
        string? purchaseOrder = null)
    {
        var now = DateTime.UtcNow;

        // Calculate due date for account customers
        DateTime? dueDate = hasAccountTerms && paymentTermsDays.HasValue
            ? now.AddDays(paymentTermsDays.Value)
            : null;

        return new Invoice
        {
            Id = GuidExtensions.NewSequentialGuid,
            InvoiceNumber = invoiceNumber,
            CustomerId = customerId,
            BasketId = basket.Id, // For finding existing unpaid invoices when user returns to checkout
            BillingAddress = billingAddress,
            ShippingAddress = ReferenceEquals(billingAddress, shippingAddress)
                ? shippingAddress.Clone()
                : shippingAddress,
            PurchaseOrder = string.IsNullOrWhiteSpace(purchaseOrder) ? null : purchaseOrder.Trim(),
            CurrencyCode = presentmentCurrency,
            CurrencySymbol = currencyService.GetCurrency(presentmentCurrency).Symbol,
            StoreCurrencyCode = storeCurrency,
            SubTotal = basket.SubTotal,
            Discount = basket.Discount,
            AdjustedSubTotal = basket.AdjustedSubTotal,
            Tax = basket.Tax,
            Total = basket.Total,
            DueDate = dueDate,
            UtmSource = basket.UtmSource,
            UtmMedium = basket.UtmMedium,
            UtmCampaign = basket.UtmCampaign,
            UtmTerm = basket.UtmTerm,
            UtmContent = basket.UtmContent,
            ClickId = basket.ClickId,
            ReferringSite = basket.ReferringSite,
            LandingPage = basket.LandingPage,
            Source = source ?? new InvoiceSource
            {
                Type = Constants.InvoiceSources.Web,
                DisplayName = "Online Store",
                SessionId = basket.Id.ToString(),
                RecordedAtUtc = now
            },
            // Note: Discounts are now stored as LineItem with LineItemType.Discount on the Order,
            // not as Adjustments on the Invoice. The basket's discount line items will flow
            // through to the Order.LineItems during order creation.
            DateCreated = now,
            DateUpdated = now
        };
    }

    /// <summary>
    /// Creates a manual invoice for admin-created orders.
    /// </summary>
    /// <param name="invoiceNumber">The invoice number to assign.</param>
    /// <param name="customerId">The customer ID.</param>
    /// <param name="billingAddress">The billing address.</param>
    /// <param name="shippingAddress">The shipping address.</param>
    /// <param name="currencyCode">The currency code.</param>
    /// <param name="subTotal">The sub total amount.</param>
    /// <param name="tax">The tax amount.</param>
    /// <param name="total">The total amount.</param>
    /// <param name="authorName">Optional author name for the note.</param>
    /// <param name="authorId">Optional author ID for the note.</param>
    /// <param name="hasAccountTerms">Whether the customer has account terms enabled.</param>
    /// <param name="paymentTermsDays">Payment terms in days (e.g., 30 for Net 30).</param>
    public Invoice CreateManual(
        string invoiceNumber,
        Guid customerId,
        Address billingAddress,
        Address shippingAddress,
        string currencyCode,
        decimal subTotal,
        decimal tax,
        decimal total,
        string? authorName = null,
        Guid? authorId = null,
        bool hasAccountTerms = false,
        int? paymentTermsDays = null)
    {
        var now = DateTime.UtcNow;

        // Calculate due date for account customers
        DateTime? dueDate = hasAccountTerms && paymentTermsDays.HasValue
            ? now.AddDays(paymentTermsDays.Value)
            : null;

        return new Invoice
        {
            Id = GuidExtensions.NewSequentialGuid,
            InvoiceNumber = invoiceNumber,
            CustomerId = customerId,
            BillingAddress = billingAddress,
            ShippingAddress = ReferenceEquals(billingAddress, shippingAddress)
                ? shippingAddress.Clone()
                : shippingAddress,
            Channel = "Manual order",
            CurrencyCode = currencyCode,
            CurrencySymbol = currencyService.GetCurrency(currencyCode).Symbol,
            StoreCurrencyCode = currencyCode,
            SubTotal = currencyService.Round(subTotal, currencyCode),
            Discount = 0,
            AdjustedSubTotal = currencyService.Round(subTotal, currencyCode),
            Tax = currencyService.Round(tax, currencyCode),
            Total = currencyService.Round(total, currencyCode),
            DueDate = dueDate,
            Source = new InvoiceSource
            {
                Type = Constants.InvoiceSources.Draft,
                DisplayName = "Manual order",
                SourceId = authorId?.ToString(),
                SourceName = authorName,
                RecordedAtUtc = now
            },
            DateCreated = now,
            DateUpdated = now,
            Notes =
            [
                new InvoiceNote
                {
                    DateCreated = now,
                    Description = "Manual order created",
                    AuthorId = authorId,
                    Author = authorName ?? "System",
                    VisibleToCustomer = false
                }
            ]
        };
    }

    /// <summary>
    /// Creates an invoice record during historical data import.
    /// BasketId and DueDate remain null so expiration and reminder jobs never touch imported history.
    /// </summary>
    public Invoice CreateForImport(ImportInvoiceCreationParameters parameters)
    {
        var currencyInfo = currencyService.GetCurrency(parameters.CurrencyCode);
        var extendedData = parameters.ExtendedData != null
            ? new Dictionary<string, object>(parameters.ExtendedData, StringComparer.OrdinalIgnoreCase)
            : [];
        if (parameters.ShippingPricesIncludeTax is { } shippingPricesIncludeTax)
        {
            extendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = shippingPricesIncludeTax;
        }

        if (parameters.ShippingTaxRate is { } shippingTaxRate)
        {
            extendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = shippingTaxRate;
        }

        return new Invoice
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = parameters.StoreId,
            InvoiceNumber = parameters.InvoiceNumber,
            CustomerId = parameters.CustomerId,
            BasketId = null,
            DueDate = null,
            BillingAddress = parameters.BillingAddress,
            ShippingAddress = ReferenceEquals(parameters.BillingAddress, parameters.ShippingAddress)
                ? parameters.ShippingAddress.Clone()
                : parameters.ShippingAddress,
            Channel = parameters.Channel,
            CurrencyCode = parameters.CurrencyCode,
            CurrencySymbol = currencyInfo.Symbol,
            StoreCurrencyCode = parameters.StoreCurrencyCode,
            PricingExchangeRate = parameters.PricingExchangeRate,
            PricingExchangeRateSource = parameters.PricingExchangeRateSource,
            PricingExchangeRateTimestampUtc = parameters.PricingExchangeRateTimestampUtc,
            PricesIncludeTax = parameters.PricesIncludeTax,
            SubTotal = currencyService.Round(parameters.SubTotal, parameters.CurrencyCode),
            Discount = currencyService.Round(parameters.Discount, parameters.CurrencyCode),
            AdjustedSubTotal = currencyService.Round(parameters.AdjustedSubTotal, parameters.CurrencyCode),
            Tax = currencyService.Round(parameters.Tax, parameters.CurrencyCode),
            Total = currencyService.Round(parameters.Total, parameters.CurrencyCode),
            SubTotalInStoreCurrency = parameters.SubTotalInStoreCurrency.HasValue
                ? currencyService.Round(parameters.SubTotalInStoreCurrency.Value, parameters.StoreCurrencyCode)
                : null,
            DiscountInStoreCurrency = parameters.DiscountInStoreCurrency.HasValue
                ? currencyService.Round(parameters.DiscountInStoreCurrency.Value, parameters.StoreCurrencyCode)
                : null,
            TaxInStoreCurrency = parameters.TaxInStoreCurrency.HasValue
                ? currencyService.Round(parameters.TaxInStoreCurrency.Value, parameters.StoreCurrencyCode)
                : null,
            TotalInStoreCurrency = parameters.TotalInStoreCurrency.HasValue
                ? currencyService.Round(parameters.TotalInStoreCurrency.Value, parameters.StoreCurrencyCode)
                : null,
            DateCreated = parameters.DateCreatedUtc,
            DateUpdated = parameters.DateCreatedUtc,
            IsCancelled = parameters.IsCancelled,
            DateCancelled = parameters.DateCancelledUtc,
            CancellationReason = parameters.CancellationReason,
            Source = parameters.Source ?? new InvoiceSource
            {
                Type = Constants.InvoiceSources.Import,
                DisplayName = "Import",
                RecordedAtUtc = DateTime.UtcNow
            },
            Notes = parameters.Notes ?? [],
            ExtendedData = extendedData
        };
    }
}
