using System.Globalization;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Email.Attachments;

/// <summary>
/// Generates a PDF invoice attachment for InvoiceSavedNotification emails.
/// </summary>
public class InvoiceSavedPdfAttachment(
    IPdfService pdfService,
    ILogger<InvoiceSavedPdfAttachment> logger,
    ICurrencyService? currencyService = null) : IEmailAttachment<InvoiceSavedNotification>
{
    public string Alias => "invoice-saved-pdf";
    public string DisplayName => "PDF Invoice";
    public string? Description => "Attach a PDF copy of the invoice";
    public string? IconSvg => AttachmentIcons.Pdf;
    public Type NotificationType => typeof(InvoiceSavedNotification);

    public Task<EmailAttachmentResult?> GenerateAsync(
        EmailModel<InvoiceSavedNotification> model,
        CancellationToken ct = default)
    {
        try
        {
            var invoice = model.Notification.Invoice;
            var store = model.Store;

            // Create PDF document and ensure PdfDocument + XGraphics are disposed
            using var document = pdfService.CreateDocument($"Invoice {invoice.InvoiceNumber}");
            var (page, graphics) = pdfService.AddPage(document);
            using (graphics)
            {
                // Draw header
                var yPosition = pdfService.DrawHeader(
                    graphics, page,
                    "INVOICE",
                    store.Name ?? "Store",
                    null);

                yPosition += 20;

                // Invoice details
                pdfService.DrawText(graphics, $"Invoice #: {invoice.InvoiceNumber}", pdfService.Margins.Left, yPosition);
                yPosition += 20;
                pdfService.DrawText(graphics, $"Date: {invoice.DateCreated.ToString("MMMM dd, yyyy", CultureInfo.InvariantCulture)}", pdfService.Margins.Left, yPosition);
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
                if (!string.IsNullOrWhiteSpace(billing.CountryCode))
                {
                    pdfService.DrawText(graphics, billing.CountryCode, pdfService.Margins.Left, yPosition);
                    yPosition += 16;
                }

                yPosition += 20;

                // Line items table
                var columns = new List<PdfTableColumn>
                {
                    new("Item", 150, PdfTextAlignment.Left),
                    new("SKU", 190, PdfTextAlignment.Left),
                    new("Qty", 40, PdfTextAlignment.Right),
                    new("Price", 55, PdfTextAlignment.Right),
                    new("Total", 55, PdfTextAlignment.Right)
                };

                var rows = new List<string[]>();

                var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode)
                    ? invoice.CurrencyCode.Trim().ToUpperInvariant()
                    : store.CurrencyCode ?? string.Empty;
                var currencySymbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
                    ? invoice.CurrencySymbol
                    : (currencyService != null && !string.IsNullOrWhiteSpace(currencyCode)
                        ? currencyService.GetCurrency(currencyCode).Symbol
                        : store.CurrencySymbol ?? "$");

                var prices = ShownLinePrices.For(invoice, currencyService, currencyCode);
                var charges = ShownInvoiceCharges.For(invoice, prices, currencyService);
                if (invoice.Orders != null)
                {
                    foreach (var order in invoice.Orders)
                    {
                        if (order.LineItems == null) continue;

                        foreach (var item in order.LineItems.Where(li => li.LineItemType is not (LineItemType.Discount or LineItemType.PaymentFee)))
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
                }

                yPosition = pdfService.DrawTable(graphics, yPosition, columns, rows, pdfService.Margins.Left);
                yPosition += 20;

                // Totals
                var totalsX = page.Width.Point - pdfService.Margins.Right - 150;

                pdfService.DrawText(graphics, "Subtotal:", totalsX, yPosition);
                pdfService.DrawText(graphics, FormatCurrency(prices.SubTotal, currencySymbol, currencyCode), totalsX + 80, yPosition);
                yPosition += 18;

                var totalShippingCost = charges.Shipping;
                if (totalShippingCost > 0)
                {
                    pdfService.DrawText(graphics, "Shipping:", totalsX, yPosition);
                    pdfService.DrawText(graphics, FormatCurrency(totalShippingCost, currencySymbol, currencyCode), totalsX + 80, yPosition);
                    yPosition += 18;
                }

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
                FileName = $"Invoice-{invoice.InvoiceNumber}.pdf",
                ContentType = "application/pdf"
            };

            logger.LogDebug(
                "Generated PDF invoice attachment for invoice {InvoiceNumber} ({Size} bytes)",
                invoice.InvoiceNumber, pdfBytes.Length);

            return Task.FromResult<EmailAttachmentResult?>(result);
        }
        catch (OperationCanceledException)
        {
            throw; // Respect cancellation
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to generate PDF invoice attachment for invoice {InvoiceId}",
                model.Notification.Invoice.Id);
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
