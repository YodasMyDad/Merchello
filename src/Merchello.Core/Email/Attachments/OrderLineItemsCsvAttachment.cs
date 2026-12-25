using System.Globalization;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Email.Attachments;

/// <summary>
/// Generates a CSV line items attachment for OrderCreatedNotification emails.
/// </summary>
public class OrderLineItemsCsvAttachment(
    ILogger<OrderLineItemsCsvAttachment> logger,
    ICurrencyService? currencyService = null) : IEmailAttachment<OrderCreatedNotification>
{
    public string Alias => "order-line-items-csv";
    public string DisplayName => "Line Items CSV";
    public string? Description => "Attach a CSV spreadsheet of order line items";
    public string? IconSvg => AttachmentIcons.Csv;
    public Type NotificationType => typeof(OrderCreatedNotification);

    public Task<EmailAttachmentResult?> GenerateAsync(
        EmailModel<OrderCreatedNotification> model,
        CancellationToken ct = default)
    {
        try
        {
            var order = model.Notification.Order;
            var invoice = order.Invoice;

            if (order.LineItems == null || order.LineItems.Count == 0)
            {
                logger.LogDebug("Order {OrderId} has no line items, skipping CSV attachment", order.Id);
                return Task.FromResult<EmailAttachmentResult?>(null);
            }

            var currencyCode = !string.IsNullOrWhiteSpace(invoice?.CurrencyCode)
                ? invoice!.CurrencyCode.Trim().ToUpperInvariant()
                : model.Store.CurrencyCode ?? string.Empty;
            var currencySymbol = !string.IsNullOrWhiteSpace(invoice?.CurrencySymbol)
                ? invoice!.CurrencySymbol
                : (currencyService != null && !string.IsNullOrWhiteSpace(currencyCode)
                    ? currencyService.GetCurrency(currencyCode).Symbol
                    : model.Store.CurrencySymbol ?? "$");
            var decimalPlaces = currencyService != null && !string.IsNullOrWhiteSpace(currencyCode)
                ? currencyService.GetDecimalPlaces(currencyCode)
                : 2;
            var invoiceNumber = invoice?.InvoiceNumber ?? order.Id.ToString()[..8];

            // Define headers
            var headers = new[]
            {
                "SKU",
                "Name",
                "Quantity",
                "Unit Price",
                "Line Total",
                "Currency",
                "Tax Rate (%)",
                "Taxable"
            };

            // Build rows (excluding discount lines from item rows; summarize order subtotal + shipping accurately)
            var itemLines = order.LineItems.Where(li => li.LineItemType != LineItemType.Discount).ToList();
            var prices = invoice == null ? null : ShownLinePrices.For(invoice, currencyService, currencyCode, itemLines);
            var isTaxExempt = invoice != null && InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice);
            decimal LineTotal(LineItem item) => prices?.LineTotal(item) ?? item.Amount * item.Quantity;
            var rows = itemLines.Select(item => new[]
            {
                item.Sku ?? "",
                item.Name ?? "Unknown Item",
                item.Quantity.ToString(),
                CsvAttachmentHelper.FormatCurrency(prices?.UnitPrice(item) ?? item.Amount, currencySymbol, decimalPlaces),
                CsvAttachmentHelper.FormatCurrency(LineTotal(item), currencySymbol, decimalPlaces),
                currencyCode,
                (isTaxExempt ? 0m : item.TaxRate).ToString("0.00##", CultureInfo.InvariantCulture),
                item.IsTaxable ? "Yes" : "No"
            }).ToList();

            // Add summary row reflecting this order's total (for split-warehouse multi-order invoices, use order items + shipping)
            var isMultiOrderInvoice = invoice?.Orders is { Count: > 1 };
            var summaryTotal = isMultiOrderInvoice
                ? itemLines.Sum(LineTotal) + order.ShippingCost
                : (invoice?.Total ?? (itemLines.Sum(LineTotal) + order.ShippingCost));
            var summaryLabel = isMultiOrderInvoice ? "Order Subtotal + Shipping:" : "Order Total:";

            rows.Add([]);  // Empty row
            rows.Add(["", "", "", summaryLabel, CsvAttachmentHelper.FormatCurrency(summaryTotal, currencySymbol, decimalPlaces), currencyCode, "", ""]);

            // Generate CSV
            var csvBytes = CsvAttachmentHelper.GenerateCsv(headers, rows);

            var result = new EmailAttachmentResult
            {
                Content = csvBytes,
                FileName = $"Order-{invoiceNumber}-Items.csv",
                ContentType = "text/csv"
            };

            logger.LogDebug(
                "Generated CSV line items attachment for order {OrderId} ({ItemCount} items, {Size} bytes)",
                order.Id, order.LineItems.Count, csvBytes.Length);

            return Task.FromResult<EmailAttachmentResult?>(result);
        }
        catch (OperationCanceledException)
        {
            throw; // Respect cancellation
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to generate CSV line items attachment for order {OrderId}",
                model.Notification.Order.Id);
            throw; // The delivery then says which attachment is missing
        }
    }
}
