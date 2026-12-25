using System.Globalization;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Email.Attachments;

/// <summary>
/// Generates a PDF invoice attachment for OrderCreatedNotification emails.
/// </summary>
public class OrderInvoicePdfAttachment(
    IPdfService pdfService,
    ILogger<OrderInvoicePdfAttachment> logger,
    ICurrencyService? currencyService = null) : IEmailAttachment<OrderCreatedNotification>
{
    public string Alias => "order-invoice-pdf";
    public string DisplayName => "PDF Invoice";
    public string? Description => "Attach a PDF copy of the order invoice";
    public string? IconSvg => AttachmentIcons.Pdf;
    public Type NotificationType => typeof(OrderCreatedNotification);

    public Task<EmailAttachmentResult?> GenerateAsync(
        EmailModel<OrderCreatedNotification> model,
        CancellationToken ct = default)
    {
        try
        {
            var order = model.Notification.Order;
            var invoice = order.Invoice;
            var store = model.Store;

            if (invoice == null)
            {
                throw new InvalidOperationException($"Order {order.Id} has no associated invoice.");
            }

            // Create PDF document and ensure PdfDocument + XGraphics are disposed
            using var document = pdfService.CreateDocument($"Order Confirmation - {invoice.InvoiceNumber}");
            var (page, graphics) = pdfService.AddPage(document);
            using (graphics)
            {
                // Draw header
                var yPosition = pdfService.DrawHeader(
                    graphics, page,
                    "ORDER CONFIRMATION",
                    store.Name ?? "Store",
                    null);

                yPosition += 20;

                // Order/Invoice details
                pdfService.DrawText(graphics, $"Order #: {invoice.InvoiceNumber}", pdfService.Margins.Left, yPosition);
                yPosition += 20;
                pdfService.DrawText(graphics, $"Date: {order.DateCreated.ToString("MMMM dd, yyyy", CultureInfo.InvariantCulture)}", pdfService.Margins.Left, yPosition);
                yPosition += 40;

                // Billing address
                pdfService.DrawText(graphics, "Bill To:", pdfService.Margins.Left, yPosition, pdfService.Fonts.BodyBold);
                yPosition += 18;

                var billing = invoice.BillingAddress;
                if (!string.IsNullOrWhiteSpace(billing.Name))
                {
                    pdfService.DrawText(graphics, billing.Name, pdfService.Margins.Left, yPosition);
                    yPosition += 16;
                }
                if (!string.IsNullOrWhiteSpace(billing.AddressOne))
                {
                    pdfService.DrawText(graphics, billing.AddressOne, pdfService.Margins.Left, yPosition);
                    yPosition += 16;
                }
                if (!string.IsNullOrWhiteSpace(billing.AddressTwo))
                {
                    pdfService.DrawText(graphics, billing.AddressTwo, pdfService.Margins.Left, yPosition);
                    yPosition += 16;
                }

                var cityStateZip = string.Join(", ",
                    new[] { billing.TownCity, billing.CountyState?.Name, billing.PostalCode }
                        .Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(cityStateZip))
                {
                    pdfService.DrawText(graphics, cityStateZip, pdfService.Margins.Left, yPosition);
                    yPosition += 16;
                }

                yPosition += 20;

                // Shipping address (if different)
                var shipping = invoice.ShippingAddress;
                if (shipping.AddressOne != billing.AddressOne || shipping.TownCity != billing.TownCity)
                {
                    pdfService.DrawText(graphics, "Ship To:", pdfService.Margins.Left + 250, yPosition - 74, pdfService.Fonts.BodyBold);
                    var shipY = yPosition - 56;

                    if (!string.IsNullOrWhiteSpace(shipping.Name))
                    {
                        pdfService.DrawText(graphics, shipping.Name, pdfService.Margins.Left + 250, shipY);
                        shipY += 16;
                    }
                    if (!string.IsNullOrWhiteSpace(shipping.AddressOne))
                    {
                        pdfService.DrawText(graphics, shipping.AddressOne, pdfService.Margins.Left + 250, shipY);
                        shipY += 16;
                    }
                    if (!string.IsNullOrWhiteSpace(shipping.AddressTwo))
                    {
                        pdfService.DrawText(graphics, shipping.AddressTwo, pdfService.Margins.Left + 250, shipY);
                        shipY += 16;
                    }

                    var shipCityStateZip = string.Join(", ",
                        new[] { shipping.TownCity, shipping.CountyState?.Name, shipping.PostalCode }
                            .Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (!string.IsNullOrWhiteSpace(shipCityStateZip))
                    {
                        pdfService.DrawText(graphics, shipCityStateZip, pdfService.Margins.Left + 250, shipY);
                    }
                }

                // Line items table
                var columns = new List<PdfTableColumn>
                {
                    new("Item", 150, PdfTextAlignment.Left),
                    new("SKU", 190, PdfTextAlignment.Left),
                    new("Qty", 40, PdfTextAlignment.Right),
                    new("Price", 55, PdfTextAlignment.Right),
                    new("Total", 55, PdfTextAlignment.Right)
                };

                var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode)
                    ? invoice.CurrencyCode.Trim().ToUpperInvariant()
                    : store.CurrencyCode ?? string.Empty;
                var currencySymbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
                    ? invoice.CurrencySymbol
                    : (currencyService != null && !string.IsNullOrWhiteSpace(currencyCode)
                        ? currencyService.GetCurrency(currencyCode).Symbol
                        : store.CurrencySymbol ?? "$");

                var rows = new List<string[]>();
                var ordersToInclude = invoice.Orders is { Count: > 0 }
                    ? invoice.Orders
                    : [order];

                var prices = ShownLinePrices.For(invoice, currencyService, currencyCode, order.LineItems);
                var charges = ShownInvoiceCharges.For(invoice, prices, currencyService);
                foreach (var invoiceOrder in ordersToInclude)
                {
                    if (invoiceOrder.LineItems == null) continue;

                    foreach (var item in invoiceOrder.LineItems.Where(li => li.LineItemType is not (LineItemType.Discount or LineItemType.PaymentFee)))
                    {
                        rows.Add(
                        [
                            item.Name ?? "Unknown Item",
                            item.Sku ?? "",
                            item.Quantity.ToString(CultureInfo.InvariantCulture),
                            FormatCurrency(prices.UnitPrice(item), currencySymbol, currencyCode),
                            FormatCurrency(prices.LineTotal(item), currencySymbol, currencyCode)
                        ]);
                    }
                }

                yPosition = pdfService.DrawTable(graphics, yPosition, columns, rows, pdfService.Margins.Left);
                yPosition += 20;

                // Shipping line (sum across all orders on the invoice to match invoice totals)
                var totalShippingCost = invoice.Orders is { Count: > 0 } ? charges.Shipping : order.ShippingCost;
                if (totalShippingCost > 0)
                {
                    var shippingX = page.Width.Point - pdfService.Margins.Right - 150;
                    pdfService.DrawText(graphics, "Shipping:", shippingX, yPosition);
                    pdfService.DrawText(graphics, FormatCurrency(totalShippingCost, currencySymbol, currencyCode), shippingX + 80, yPosition);
                    yPosition += 18;
                }

                // Totals
                var totalsX = page.Width.Point - pdfService.Margins.Right - 150;

                pdfService.DrawText(graphics, "Subtotal:", totalsX, yPosition);
                pdfService.DrawText(graphics, FormatCurrency(prices.SubTotal, currencySymbol, currencyCode), totalsX + 80, yPosition);
                yPosition += 18;

                if (prices.Discount > 0)
                {
                    pdfService.DrawText(graphics, "Discount:", totalsX, yPosition);
                    pdfService.DrawText(graphics, $"-{FormatCurrency(prices.Discount, currencySymbol, currencyCode)}", totalsX + 80, yPosition);
                    yPosition += 18;
                }

                if (charges.PaymentFee > 0)
                {
                    pdfService.DrawText(graphics, "Payment Fee:", totalsX, yPosition);
                    pdfService.DrawText(graphics, FormatCurrency(charges.PaymentFee, currencySymbol, currencyCode), totalsX + 80, yPosition);
                    yPosition += 18;
                }

                if (invoice.Tax > 0)
                {
                    pdfService.DrawText(graphics, invoice.PricesIncludeTax ? "Tax (included):" : "Tax:", totalsX, yPosition);
                    pdfService.DrawText(graphics, FormatCurrency(invoice.Tax, currencySymbol, currencyCode), totalsX + 80, yPosition);
                    yPosition += 18;
                }

                if (charges.AdjustmentsAfterTax != 0m)
                {
                    pdfService.DrawText(graphics, "Adjustments:", totalsX, yPosition);
                    pdfService.DrawText(graphics, FormatCurrency(charges.AdjustmentsAfterTax, currencySymbol, currencyCode), totalsX + 80, yPosition);
                    yPosition += 18;
                }

                pdfService.DrawLine(graphics, yPosition, totalsX, pdfService.Margins.Right, page);
                yPosition += 10;

                var totalDisplay = !string.IsNullOrWhiteSpace(currencyCode)
                    ? $"{FormatCurrency(invoice.Total, currencySymbol, currencyCode)} {currencyCode}"
                    : FormatCurrency(invoice.Total, currencySymbol, currencyCode);
                pdfService.DrawText(graphics, "Total:", totalsX, yPosition, pdfService.Fonts.BodyBold);
                pdfService.DrawText(graphics, totalDisplay, totalsX + 80, yPosition, pdfService.Fonts.BodyBold);

                // Footer
                pdfService.DrawFooter(graphics, page, 1, 1, DateTime.UtcNow);
            }

            // Save to bytes
            var pdfBytes = pdfService.SaveToBytes(document);

            var result = new EmailAttachmentResult
            {
                Content = pdfBytes,
                FileName = $"Order-{invoice.InvoiceNumber}.pdf",
                ContentType = "application/pdf"
            };

            logger.LogDebug(
                "Generated PDF order attachment for order {OrderId} ({Size} bytes)",
                order.Id, pdfBytes.Length);

            return Task.FromResult<EmailAttachmentResult?>(result);
        }
        catch (OperationCanceledException)
        {
            throw; // Respect cancellation
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to generate PDF order attachment for order {OrderId}",
                model.Notification.Order.Id);
            throw; // The delivery then says which attachment is missing
        }
    }

    private string FormatCurrency(decimal value, string symbol, string? currencyCode)
    {
        if (currencyService != null && !string.IsNullOrWhiteSpace(currencyCode))
        {
            return currencyService.FormatWithSymbol(value, symbol, currencyService.GetDecimalPlaces(currencyCode));
        }

        return $"{symbol}{value.ToString("N2", CultureInfo.InvariantCulture)}";
    }
}
