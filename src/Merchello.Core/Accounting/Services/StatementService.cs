using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Service for generating customer statements, account management, and outstanding balance tracking.
/// </summary>
public class StatementService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    ICurrencyService currencyService,
    IPdfService pdfService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IExchangeRateCache? exchangeRateCache = null,
    ILogger<StatementService>? logger = null) : IStatementService
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    /// <inheritdoc />
    public async Task<CustomerStatementDto> GetStatementDataAsync(
        GenerateStatementParameters parameters,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var periodEnd = parameters.PeriodEnd.HasValue
            ? (parameters.PeriodEnd.Value.TimeOfDay == TimeSpan.Zero
                ? parameters.PeriodEnd.Value.Date.AddDays(1).AddTicks(-1)
                : parameters.PeriodEnd.Value)
            : now;
        var periodStart = parameters.PeriodStart ?? DateTime.MinValue;

        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(ct);

        Merchello.Core.Customers.Models.Customer? customer;
        List<Invoice> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (customer, invoices) = await scope.ExecuteWithContextAsync(async db =>
            {
                // Get customer details
                var loadedCustomer = await db.Customers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == parameters.CustomerId, ct);

                if (loadedCustomer == null)
                {
                    return ((Merchello.Core.Customers.Models.Customer?)null, new List<Invoice>());
                }

                // Get all invoices for this customer in active store scope
                var loadedInvoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .AsSplitQuery()
                    .Include(i => i.Payments)
                    .Include(i => i.Orders)
                    .Where(i => i.CustomerId == parameters.CustomerId && !i.IsDeleted && !i.IsCancelled)
                    .OrderBy(i => i.DateCreated)
                    .ToListAsync(ct);

                return (loadedCustomer, loadedInvoices);
            });

            scope.Complete();
        }

        if (customer == null)
        {
            throw new InvalidOperationException($"Customer {parameters.CustomerId} not found.");
        }

        // Orders that were placed with another address than the customer's may be somebody else's
        var omittedInvoices = invoices.Where(OrderPlacedWithoutAccount.IsPlacedWithOtherAddress).ToList();
        invoices = invoices.Except(omittedInvoices).ToList();

        var distinctCurrencies = invoices
            .Select(i => i.CurrencyCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var useStoreCurrency = distinctCurrencies.Count > 1;
        var currencyCode = useStoreCurrency
            ? effectiveStoreCurrency
            : distinctCurrencies.FirstOrDefault() ?? effectiveStoreCurrency;

        var fx = await ReportingCurrencyConverter.CreateAsync(
            exchangeRateCache,
            currencyService,
            useStoreCurrency ? invoices.Select(i => i.StoreCurrencyCode) : [],
            effectiveStoreCurrency,
            ct);

        // A mixed-currency statement is drawn in the store currency: invoices that cannot be converted are left
        // out as a whole (debit, payments and aging) instead of being counted 1:1.
        var statementInvoices = useStoreCurrency
            ? ExcludeUnconvertibleInvoices(invoices, effectiveStoreCurrency, fx)
            : invoices;

        // Calculate opening balance (unpaid amount before period start, excluding refunded/settled invoices)
        decimal openingBalance = 0;
        foreach (var invoice in statementInvoices.Where(i => i.DateCreated < periodStart))
        {
            var invoiceStoreCurrency = ResolveInvoiceStoreCurrency(invoice, effectiveStoreCurrency);
            var paymentsBeforePeriod = (invoice.Payments ?? [])
                .Where(p => IsSettledStatementPayment(p) && p.DateCreated < periodStart)
                .ToList();

            var priorStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = paymentsBeforePeriod,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoiceStoreCurrency
            });

            if (IsInvoiceSettledOrRefunded(priorStatus, invoice.Total))
            {
                continue;
            }

            if (useStoreCurrency)
            {
                var balanceInInvoiceStore = priorStatus.BalanceDueInStoreCurrency
                    ?? ResolveStoreCurrencyAmount(priorStatus.BalanceDue, invoice, invoiceStoreCurrency);
                openingBalance += ConvertToReportingCurrency(balanceInInvoiceStore, invoiceStoreCurrency, fx);
            }
            else
            {
                openingBalance += priorStatus.BalanceDue;
            }
        }

        // Build statement lines for transactions within the period
        var lines = new List<StatementLineDto>();
        decimal runningBalance = openingBalance;

        // Get all transactions in period, ordered by date
        var transactions = new List<(DateTime Date, int SortOrder, string Type, string Reference, string Description, decimal? Debit, decimal? Credit)>();

        foreach (var invoice in statementInvoices)
        {
            var invoiceStoreCurrency = ResolveInvoiceStoreCurrency(invoice, effectiveStoreCurrency);
            var invoiceAmount = useStoreCurrency
                ? ConvertToReportingCurrency(
                    invoice.TotalInStoreCurrency ?? ResolveStoreCurrencyAmount(invoice.Total, invoice, invoiceStoreCurrency),
                    invoiceStoreCurrency,
                    fx)
                : invoice.Total;

            // Add invoice if created within period
            if (invoice.DateCreated >= periodStart && invoice.DateCreated <= periodEnd)
            {
                transactions.Add((
                    Date: invoice.DateCreated,
                    SortOrder: 0,
                    Type: "Invoice",
                    Reference: invoice.InvoiceNumber,
                    Description: GetInvoiceDescription(invoice),
                    Debit: invoiceAmount,
                    Credit: null
                ));
            }

            // Add settled payments and refunds in chronological order (exclude uncaptured Authorized and Voided payments)
            var netPaidOnInvoice = 0m;
            foreach (var payment in (invoice.Payments ?? [])
                         .Where(IsSettledStatementPayment)
                         .OrderBy(p => p.DateCreated))
            {
                var paymentAmount = useStoreCurrency
                    ? ConvertToReportingCurrency(
                        payment.AmountInStoreCurrency ?? ResolveStoreCurrencyAmount(payment.Amount, invoice, invoiceStoreCurrency),
                        invoiceStoreCurrency,
                        fx)
                    : payment.Amount;
                var isRefund = payment.PaymentType is PaymentType.Refund or PaymentType.PartialRefund;
                var isChargeback = payment.PaymentType == PaymentType.Chargeback;

                if (isRefund)
                {
                    var refundAbs = Math.Abs(paymentAmount);
                    var netBefore = netPaidOnInvoice;
                    netPaidOnInvoice -= refundAbs;
                    var netAfter = netPaidOnInvoice;

                    if (payment.DateCreated >= periodStart && payment.DateCreated <= periodEnd)
                    {
                        transactions.Add((
                            Date: payment.DateCreated,
                            SortOrder: 1,
                            Type: "Refund",
                            Reference: invoice.InvoiceNumber,
                            Description: payment.PaymentMethod ?? payment.PaymentProviderAlias ?? "Refund",
                            Debit: refundAbs,
                            Credit: null
                        ));

                        // Only offset the portion of the refund that reduced payment against the invoice debt
                        // (not an overpayment refund, which simply returns excess funds above the invoice total).
                        var creditNoteAmount = Math.Max(
                            0m,
                            Math.Min(netBefore, invoiceAmount) - Math.Max(0m, Math.Min(netAfter, invoiceAmount)));
                        if (creditNoteAmount > 0m)
                        {
                            transactions.Add((
                                Date: payment.DateCreated,
                                SortOrder: 2,
                                Type: "Credit Note",
                                Reference: invoice.InvoiceNumber,
                                Description: $"Credit adjustment for {invoice.InvoiceNumber}",
                                Debit: null,
                                Credit: creditNoteAmount
                            ));
                        }
                    }
                }
                else if (isChargeback)
                {
                    var chargebackAbs = Math.Abs(paymentAmount);
                    var netBefore = netPaidOnInvoice;
                    netPaidOnInvoice -= chargebackAbs;
                    var netAfter = netPaidOnInvoice;

                    if (payment.DateCreated >= periodStart && payment.DateCreated <= periodEnd)
                    {
                        transactions.Add((
                            Date: payment.DateCreated,
                            SortOrder: 1,
                            Type: "Chargeback",
                            Reference: invoice.InvoiceNumber,
                            Description: payment.Description ?? payment.PaymentMethod ?? payment.PaymentProviderAlias ?? "Chargeback",
                            Debit: chargebackAbs,
                            Credit: null
                        ));

                        // Offset the charged-back portion against A/R so customer statements do not bill the customer
                        // for bank-reversed dispute losses (matches Aging & Outstanding Balances).
                        var disputeAdjustmentAmount = Math.Max(
                            0m,
                            Math.Min(netBefore, invoiceAmount) - Math.Max(0m, Math.Min(netAfter, invoiceAmount)));
                        if (disputeAdjustmentAmount > 0m)
                        {
                            transactions.Add((
                                Date: payment.DateCreated,
                                SortOrder: 2,
                                Type: "Dispute Adjustment",
                                Reference: invoice.InvoiceNumber,
                                Description: $"Dispute write-off adjustment for {invoice.InvoiceNumber}",
                                Debit: null,
                                Credit: disputeAdjustmentAmount
                            ));
                        }
                    }
                }
                else
                {
                    netPaidOnInvoice += paymentAmount;

                    if (payment.DateCreated >= periodStart && payment.DateCreated <= periodEnd)
                    {
                        transactions.Add((
                            Date: payment.DateCreated,
                            SortOrder: 1,
                            Type: "Payment",
                            Reference: invoice.InvoiceNumber,
                            Description: payment.PaymentMethod ?? payment.PaymentProviderAlias ?? "Payment",
                            Debit: null,
                            Credit: paymentAmount
                        ));
                    }
                }
            }
        }

        // Sort all transactions chronologically and build statement lines
        foreach (var tx in transactions.OrderBy(t => t.Date).ThenBy(t => t.SortOrder))
        {
            if (tx.Debit.HasValue)
                runningBalance += tx.Debit.Value;
            if (tx.Credit.HasValue)
                runningBalance -= tx.Credit.Value;

            lines.Add(new StatementLineDto
            {
                Date = tx.Date,
                Type = tx.Type,
                Reference = tx.Reference,
                Description = tx.Description,
                Debit = tx.Debit,
                Credit = tx.Credit,
                Balance = runningBalance
            });
        }

        // Calculate aging buckets based on unpaid invoices as of periodEnd
        var aging = CalculateAging(statementInvoices, periodEnd, useStoreCurrency, effectiveStoreCurrency, fx);
        fx.LogSkipped(logger, "Customer statement");

        // Get billing address from most recent invoice
        var latestInvoice = invoices.OrderByDescending(i => i.DateCreated).FirstOrDefault();
        var billingAddress = latestInvoice?.BillingAddress != null
            ? new StatementAddressDto
            {
                Company = latestInvoice.BillingAddress.Company,
                AddressOne = latestInvoice.BillingAddress.AddressOne,
                AddressTwo = latestInvoice.BillingAddress.AddressTwo,
                TownCity = latestInvoice.BillingAddress.TownCity,
                CountyState = latestInvoice.BillingAddress.CountyState?.Name,
                PostalCode = latestInvoice.BillingAddress.PostalCode,
                Country = latestInvoice.BillingAddress.CountryCode
            }
            : null;

        return new CustomerStatementDto
        {
            CustomerId = customer.Id,
            CustomerName = GetCustomerName(customer.FirstName, customer.LastName, customer.Email),
            CustomerEmail = customer.Email,
            BillingAddress = billingAddress,
            StatementDate = now,
            PeriodStart = periodStart == DateTime.MinValue ? invoices.MinBy(i => i.DateCreated)?.DateCreated ?? now : periodStart,
            PeriodEnd = periodEnd,
            OpeningBalance = openingBalance,
            Lines = lines,
            ClosingBalance = runningBalance,
            Aging = aging,
            CurrencyCode = currencyCode,
            PaymentTermsDays = customer.PaymentTermsDays,
            CreditLimit = customer.CreditLimit,
            CreditLimitCurrencyCode = effectiveStoreCurrency,
            OmittedInvoiceCount = omittedInvoices.Count(i => i.DateCreated <= periodEnd)
        };
    }

    /// <inheritdoc />
    public async Task<byte[]> GenerateStatementPdfAsync(
        GenerateStatementParameters parameters,
        CancellationToken ct = default) =>
        (await GenerateStatementAsync(parameters, ct)).Pdf;

    /// <inheritdoc />
    public async Task<CustomerStatementPdf> GenerateStatementAsync(
        GenerateStatementParameters parameters,
        CancellationToken ct = default)
    {
        var statement = await GetStatementDataAsync(parameters, ct);
        var effectiveStore = await GetEffectiveStoreSettingsAsync(ct);
        return new CustomerStatementPdf(
            GeneratePdf(statement, parameters.CompanyName, parameters.CompanyAddress, effectiveStore),
            statement.OmittedInvoiceCount);
    }

    private byte[] GeneratePdf(
        CustomerStatementDto statement,
        string? companyName,
        string? companyAddress,
        StoreSettings effectiveStore)
    {
        using var document = pdfService.CreateDocument("Customer Statement");
        var pages = new List<(PdfSharp.Pdf.PdfPage Page, XGraphics Graphics)>();

        try
        {
            var resolvedCompanyName = companyName ?? effectiveStore.Name ?? "Store";
            var resolvedCompanyAddress = companyAddress ?? effectiveStore.Address;

            var (page, graphics) = pdfService.AddPage(document);
            pages.Add((page, graphics));

            var y = pdfService.DrawHeader(
                graphics,
                page,
                "Customer Statement",
                resolvedCompanyName,
                resolvedCompanyAddress);

            // Statement info section
            y = DrawStatementInfo(graphics, page, statement, y);

            // Customer address section
            if (statement.BillingAddress != null)
            {
                y = DrawCustomerAddress(graphics, statement.BillingAddress, y);
            }

            y += 10;

            // Account summary
            y = DrawAccountSummary(graphics, page, statement, y);

            y += 15;

            // Transaction table (paginated cleanly across A4 pages so rows never clip)
            var (txPage, txGraphics, txY) = DrawPaginatedTransactionTable(
                document,
                pages,
                page,
                graphics,
                statement,
                y,
                resolvedCompanyName,
                resolvedCompanyAddress);
            page = txPage;
            graphics = txGraphics;
            y = txY;

            // Aging summary (move to new page if insufficient room above footer)
            if (statement.Aging.Total > 0)
            {
                var maxContentY = page.Height.Point - pdfService.Margins.Bottom - 25;
                if (y + 85 > maxContentY)
                {
                    (page, graphics) = pdfService.AddPage(document);
                    pages.Add((page, graphics));
                    y = pdfService.DrawHeader(
                        graphics,
                        page,
                        "Customer Statement (Continued)",
                        resolvedCompanyName,
                        resolvedCompanyAddress);
                }
                else
                {
                    y += 15;
                }

                DrawAgingSummary(graphics, page, statement, y);
            }

            // Draw footers with accurate Page X of N across every generated page
            var totalPages = pages.Count;
            for (var i = 0; i < totalPages; i++)
            {
                pdfService.DrawFooter(pages[i].Graphics, pages[i].Page, i + 1, totalPages, statement.StatementDate);
            }
        }
        finally
        {
            foreach (var (_, g) in pages)
            {
                g?.Dispose();
            }
        }

        return pdfService.SaveToBytes(document);
    }

    private async Task<StoreSettings> GetEffectiveStoreSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings.Store;
        }

        var runtimeSettings = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtimeSettings.Merchello.Store ?? _settings.Store;
    }

    private async Task<string> GetEffectiveStoreCurrencyCodeAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings.StoreCurrencyCode;
        }

        var runtimeSettings = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return !string.IsNullOrWhiteSpace(runtimeSettings.Merchello.StoreCurrencyCode)
            ? runtimeSettings.Merchello.StoreCurrencyCode
            : _settings.StoreCurrencyCode;
    }

    private double DrawStatementInfo(XGraphics graphics, PdfSharp.Pdf.PdfPage page, CustomerStatementDto statement, double startY)
    {
        var y = startY;
        var leftCol = pdfService.Margins.Left;
        var rightCol = page.Width.Point - pdfService.Margins.Right - 150;

        // Left side - Statement details
        pdfService.DrawText(graphics, "Statement Date:", leftCol, y, pdfService.Fonts.BodyBold);
        pdfService.DrawText(graphics, statement.StatementDate.ToString("dd MMM yyyy"), leftCol + 100, y);
        y += 15;

        pdfService.DrawText(graphics, "Period:", leftCol, y, pdfService.Fonts.BodyBold);
        var periodText = $"{statement.PeriodStart:dd MMM yyyy} - {statement.PeriodEnd:dd MMM yyyy}";
        pdfService.DrawText(graphics, periodText, leftCol + 100, y);
        y += 15;

        if (statement.PaymentTermsDays.HasValue)
        {
            pdfService.DrawText(graphics, "Payment Terms:", leftCol, y, pdfService.Fonts.BodyBold);
            pdfService.DrawText(graphics, $"Net {statement.PaymentTermsDays} days", leftCol + 100, y);
            y += 15;
        }

        // Right side - Customer details (drawn at startY)
        var rightY = startY;
        pdfService.DrawText(graphics, "Customer:", rightCol, rightY, pdfService.Fonts.BodyBold);
        rightY += 15;
        pdfService.DrawText(graphics, statement.CustomerName, rightCol, rightY);
        rightY += 12;
        pdfService.DrawText(graphics, statement.CustomerEmail, rightCol, rightY, pdfService.Fonts.Small);

        return Math.Max(y, rightY) + 10;
    }

    private double DrawCustomerAddress(XGraphics graphics, StatementAddressDto address, double startY)
    {
        var y = startY;
        var x = pdfService.Margins.Left;

        pdfService.DrawText(graphics, "Billing Address:", x, y, pdfService.Fonts.BodyBold);
        y += 15;

        if (!string.IsNullOrEmpty(address.Company))
        {
            pdfService.DrawText(graphics, address.Company, x, y, pdfService.Fonts.Small);
            y += 12;
        }
        if (!string.IsNullOrEmpty(address.AddressOne))
        {
            pdfService.DrawText(graphics, address.AddressOne, x, y, pdfService.Fonts.Small);
            y += 12;
        }
        if (!string.IsNullOrEmpty(address.AddressTwo))
        {
            pdfService.DrawText(graphics, address.AddressTwo, x, y, pdfService.Fonts.Small);
            y += 12;
        }

        var cityRegionPostal = string.Join(", ", new[]
        {
            address.TownCity,
            address.CountyState,
            address.PostalCode
        }.Where(s => !string.IsNullOrEmpty(s)));

        if (!string.IsNullOrEmpty(cityRegionPostal))
        {
            pdfService.DrawText(graphics, cityRegionPostal, x, y, pdfService.Fonts.Small);
            y += 12;
        }

        if (!string.IsNullOrEmpty(address.Country))
        {
            pdfService.DrawText(graphics, address.Country, x, y, pdfService.Fonts.Small);
            y += 12;
        }

        return y;
    }

    private double DrawAccountSummary(XGraphics graphics, PdfSharp.Pdf.PdfPage page, CustomerStatementDto statement, double startY)
    {
        var y = startY;
        // 3 boxes fit cleanly within 515pt A4 printable width (3 * 162 + 2 * 14 = 514pt)
        var boxWidth = 162.0;
        var boxHeight = 50.0;
        var boxSpacing = 14.0;
        var startX = pdfService.Margins.Left;

        // Opening Balance box
        DrawSummaryBox(graphics, startX, y, boxWidth, boxHeight, "Opening Balance",
            currencyService.FormatAmount(statement.OpeningBalance, statement.CurrencyCode));

        // Closing Balance box
        DrawSummaryBox(graphics, startX + boxWidth + boxSpacing, y, boxWidth, boxHeight, "Closing Balance",
            currencyService.FormatAmount(statement.ClosingBalance, statement.CurrencyCode),
            statement.ClosingBalance > 0 ? XBrushes.DarkRed : XBrushes.DarkGreen);

        // Credit Limit box (if applicable - always denominated in store currency)
        if (statement.CreditLimit.HasValue)
        {
            var creditCurrency = !string.IsNullOrWhiteSpace(statement.CreditLimitCurrencyCode)
                ? statement.CreditLimitCurrencyCode
                : statement.CurrencyCode;
            var formattedLimit = currencyService.FormatAmount(statement.CreditLimit.Value, creditCurrency);
            if (!string.Equals(creditCurrency, statement.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                formattedLimit = $"{formattedLimit} ({creditCurrency})";
            }

            DrawSummaryBox(graphics, startX + (boxWidth + boxSpacing) * 2, y, boxWidth, boxHeight, "Credit Limit", formattedLimit);
        }

        return y + boxHeight + 5;
    }

    private void DrawSummaryBox(XGraphics graphics, double x, double y, double width, double height, string label, string value, XBrush? valueBrush = null)
    {
        // Draw box background
        graphics.DrawRectangle(new XSolidBrush(XColor.FromGrayScale(0.95)), x, y, width, height);
        graphics.DrawRectangle(new XPen(XColors.LightGray, 0.5), x, y, width, height);

        // Draw label
        pdfService.DrawText(graphics, label, x + 10, y + 18, pdfService.Fonts.Small, XBrushes.Gray);

        // Draw value
        pdfService.DrawText(graphics, value, x + 10, y + 38, pdfService.Fonts.BodyBold, valueBrush ?? XBrushes.Black);
    }

    private (PdfSharp.Pdf.PdfPage Page, XGraphics Graphics, double Y) DrawPaginatedTransactionTable(
        PdfSharp.Pdf.PdfDocument document,
        List<(PdfSharp.Pdf.PdfPage Page, XGraphics Graphics)> pages,
        PdfSharp.Pdf.PdfPage currentPage,
        XGraphics currentGraphics,
        CustomerStatementDto statement,
        double startY,
        string companyName,
        string? companyAddress)
    {
        // Total column width = 515pt (exact printable width of A4 with 40pt left/right margins)
        var columns = new List<PdfTableColumn>
        {
            new("Date", 60),
            new("Type", 58),
            new("Reference", 80),
            new("Description", 127),
            new("Debit", 62, PdfTextAlignment.Right),
            new("Credit", 62, PdfTextAlignment.Right),
            new("Balance", 66, PdfTextAlignment.Right)
        };

        var allRows = new List<string[]>
        {
            new[]
            {
                "",
                "",
                "",
                "Opening Balance",
                "",
                "",
                currencyService.FormatAmount(statement.OpeningBalance, statement.CurrencyCode)
            }
        };

        if (statement.Lines.Count == 0)
        {
            allRows.Add([
                "",
                "",
                "",
                "No transactions in this period",
                "",
                "",
                currencyService.FormatAmount(statement.ClosingBalance, statement.CurrencyCode)
            ]);
        }
        else
        {
            foreach (var line in statement.Lines)
            {
                allRows.Add([
                    line.Date.ToString("dd/MM/yyyy"),
                    line.Type,
                    line.Reference,
                    TruncateText(line.Description, 28),
                    line.Debit.HasValue ? currencyService.FormatAmount(line.Debit.Value, statement.CurrencyCode) : "",
                    line.Credit.HasValue ? currencyService.FormatAmount(line.Credit.Value, statement.CurrencyCode) : "",
                    currencyService.FormatAmount(line.Balance, statement.CurrencyCode)
                ]);
            }
        }

        const double tableHeaderHeight = 22.0;
        const double estimatedRowHeight = 22.0;
        const double footerClearance = 30.0;

        var page = currentPage;
        var graphics = currentGraphics;
        var y = startY;
        var rowIndex = 0;

        while (rowIndex < allRows.Count)
        {
            var maxContentY = page.Height.Point - pdfService.Margins.Bottom - footerClearance;
            var availableHeight = maxContentY - y - tableHeaderHeight - 10.0;
            var rowsForThisPage = (int)Math.Floor(availableHeight / estimatedRowHeight);

            if (rowsForThisPage < 1)
            {
                (page, graphics) = pdfService.AddPage(document);
                pages.Add((page, graphics));
                y = pdfService.DrawHeader(
                    graphics,
                    page,
                    "Customer Statement (Continued)",
                    companyName,
                    companyAddress);
                maxContentY = page.Height.Point - pdfService.Margins.Bottom - footerClearance;
                rowsForThisPage = Math.Max(1, (int)Math.Floor((maxContentY - y - tableHeaderHeight - 10.0) / estimatedRowHeight));
            }

            var chunk = allRows.Skip(rowIndex).Take(rowsForThisPage).ToList();
            y = pdfService.DrawTable(graphics, y, columns, chunk, pdfService.Margins.Left);
            rowIndex += chunk.Count;
        }

        return (page, graphics, y);
    }

    private double DrawAgingSummary(XGraphics graphics, PdfSharp.Pdf.PdfPage page, CustomerStatementDto statement, double startY)
    {
        var y = startY;

        pdfService.DrawText(graphics, "Aging Summary", pdfService.Margins.Left, y, pdfService.Fonts.Subtitle);
        y += 20;

        // Total column width = 515pt (exact printable width of A4 with 40pt left/right margins)
        var columns = new List<PdfTableColumn>
        {
            new("Current (0-30 days)", 115, PdfTextAlignment.Right),
            new("31-60 days", 95, PdfTextAlignment.Right),
            new("61-90 days", 95, PdfTextAlignment.Right),
            new("Over 90 days", 95, PdfTextAlignment.Right),
            new("Total Due", 115, PdfTextAlignment.Right)
        };

        var rows = new List<string[]>
        {
            new[]
            {
                currencyService.FormatAmount(statement.Aging.Current, statement.CurrencyCode),
                currencyService.FormatAmount(statement.Aging.ThirtyPlus, statement.CurrencyCode),
                currencyService.FormatAmount(statement.Aging.SixtyPlus, statement.CurrencyCode),
                currencyService.FormatAmount(statement.Aging.NinetyPlus, statement.CurrencyCode),
                currencyService.FormatAmount(statement.Aging.Total, statement.CurrencyCode)
            }
        };

        return pdfService.DrawTable(graphics, y, columns, rows, pdfService.Margins.Left);
    }

    private StatementAgingDto CalculateAging(
        List<Invoice> invoices,
        DateTime asOfDate,
        bool useStoreCurrency,
        string reportingStoreCurrencyCode,
        ReportingCurrencyConverter fx)
    {
        decimal current = 0, thirtyPlus = 0, sixtyPlus = 0, ninetyPlus = 0;

        foreach (var invoice in invoices.Where(i => i.DateCreated <= asOfDate))
        {
            var invoiceStoreCurrency = ResolveInvoiceStoreCurrency(invoice, reportingStoreCurrencyCode);
            var paymentsAsOf = (invoice.Payments ?? [])
                .Where(p => p.DateCreated <= asOfDate)
                .ToList();

            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = paymentsAsOf,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoiceStoreCurrency
            });

            if (IsInvoiceSettledOrRefunded(paymentStatus, invoice.Total)) continue;

            decimal balance;
            if (useStoreCurrency)
            {
                var balanceInInvoiceStore = paymentStatus.BalanceDueInStoreCurrency
                    ?? ResolveStoreCurrencyAmount(paymentStatus.BalanceDue, invoice, invoiceStoreCurrency);
                balance = ConvertToReportingCurrency(balanceInInvoiceStore, invoiceStoreCurrency, fx);
            }
            else
            {
                balance = paymentStatus.BalanceDue;
            }

            if (balance <= 0) continue;

            var dueDate = invoice.DueDate ?? invoice.DateCreated;
            var daysOverdue = (asOfDate - dueDate).Days;

            if (daysOverdue <= 30)
                current += balance;
            else if (daysOverdue <= 60)
                thirtyPlus += balance;
            else if (daysOverdue <= 90)
                sixtyPlus += balance;
            else
                ninetyPlus += balance;
        }

        return new StatementAgingDto
        {
            Current = current,
            ThirtyPlus = thirtyPlus,
            SixtyPlus = sixtyPlus,
            NinetyPlus = ninetyPlus,
            Total = current + thirtyPlus + sixtyPlus + ninetyPlus
        };
    }

    private static bool IsInvoiceSettledOrRefunded(PaymentStatusDetails paymentStatus, decimal invoiceTotal)
    {
        if (paymentStatus.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack ||
            paymentStatus.TotalChargedBack > 0m)
        {
            return true;
        }

        // An invoice paid in full and later partially refunded is settled; customer does not owe the refund back
        if (paymentStatus.Status == InvoicePaymentStatus.PartiallyRefunded && paymentStatus.TotalPaid >= invoiceTotal)
        {
            return true;
        }

        return paymentStatus.BalanceDue <= 0m;
    }

    private static string GetInvoiceDescription(Invoice invoice)
    {
        var orderCount = invoice.Orders?.Count ?? 0;
        return orderCount > 0
            ? $"Invoice for {orderCount} order{(orderCount > 1 ? "s" : "")}"
            : "Invoice";
    }

    private static string GetCustomerName(string? firstName, string? lastName, string email)
    {
        var name = $"{firstName} {lastName}".Trim();
        return string.IsNullOrEmpty(name) ? email : name;
    }

    private static string TruncateText(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            return text;
        return text[..(maxLength - 3)] + "...";
    }

    #region Outstanding Balance Methods

    /// <inheritdoc />
    public async Task<List<OrderListItemDto>> GetOutstandingInvoicesForCustomerAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoices = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Include(i => i.Payments)
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.LineItems)
                .AsSplitQuery()
                .Where(i => i.CustomerId == customerId && !i.IsDeleted && !i.IsCancelled)
                .OrderBy(i => i.DueDate ?? i.DateCreated)
                .ToListAsync(cancellationToken);

            var outstandingInvoices = new List<OrderListItemDto>();

            foreach (var invoice in invoices.Where(i => !OrderPlacedWithoutAccount.IsPlacedWithOtherAddress(i)))
            {
                var invoiceStoreCurrency = ResolveInvoiceStoreCurrency(invoice, effectiveStoreCurrency);
                var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                    StoreCurrencyCode = invoiceStoreCurrency
                });

                if (IsInvoiceSettledOrRefunded(paymentStatus, invoice.Total)) continue;

                outstandingInvoices.Add(MapOutstandingInvoice(invoice, paymentStatus, now));
            }

            return outstandingInvoices;
        });
        scope.Complete();

        return result;
    }

    /// <inheritdoc />
    public async Task<OutstandingBalanceDto> GetOutstandingBalanceAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        var balances = await GetOutstandingBalancesAsync([customerId], cancellationToken);
        var storeCurrencyCode = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);
        return balances.TryGetValue(customerId, out var summary)
            ? summary
            : new OutstandingBalanceDto
            {
                TotalOutstanding = 0m,
                TotalOverdue = 0m,
                InvoiceCount = 0,
                OverdueCount = 0,
                CurrencyCode = storeCurrencyCode
            };
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, OutstandingBalanceDto>> GetOutstandingBalancesAsync(
        IEnumerable<Guid> customerIds,
        CancellationToken cancellationToken = default)
    {
        var ids = customerIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var now = DateTime.UtcNow;
        var storeCurrencyCode = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        Dictionary<Guid, Merchello.Core.Customers.Models.Customer> customers;
        List<Invoice> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (customers, invoices) = await scope.ExecuteWithContextAsync(async db =>
            {
                var loadedCustomers = await db.Customers
                    .AsNoTracking()
                    .Where(c => ids.Contains(c.Id))
                    .ToDictionaryAsync(c => c.Id, cancellationToken);

                var loadedInvoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Payments)
                    .Where(i => ids.Contains(i.CustomerId) && !i.IsDeleted && !i.IsCancelled)
                    .ToListAsync(cancellationToken);

                // Somebody else's order must not use up the customer's credit
                return (loadedCustomers, loadedInvoices.Where(i => !OrderPlacedWithoutAccount.IsPlacedWithOtherAddress(i)).ToList());
            });
            scope.Complete();
        }

        var fx = await ReportingCurrencyConverter.CreateAsync(
            exchangeRateCache,
            currencyService,
            invoices.Select(i => i.StoreCurrencyCode),
            storeCurrencyCode,
            cancellationToken);

        var invoicesByCustomer = invoices
            .GroupBy(i => i.CustomerId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var summaries = new Dictionary<Guid, OutstandingBalanceDto>(ids.Count);

        foreach (var customerId in ids)
        {
            customers.TryGetValue(customerId, out var customer);
            invoicesByCustomer.TryGetValue(customerId, out var customerInvoices);

            decimal totalOutstanding = 0;
            decimal totalOverdue = 0;
            int invoiceCount = 0;
            int overdueCount = 0;
            DateTime? nextDueDate = null;

            foreach (var invoice in customerInvoices ?? [])
            {
                var invoiceStoreCurrency = ResolveInvoiceStoreCurrency(invoice, storeCurrencyCode);
                var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                    StoreCurrencyCode = invoiceStoreCurrency
                });

                if (IsInvoiceSettledOrRefunded(paymentStatus, invoice.Total)) continue;

                // Never count an amount that cannot be converted into the store currency 1:1.
                if (!CanConvertToReportingCurrency(invoice, invoiceStoreCurrency, fx))
                {
                    RecordUnconvertibleInvoice(invoice, invoiceStoreCurrency, fx, paymentStatus.BalanceDue);
                    continue;
                }

                // Aggregate in reporting store currency so multi-store/multi-currency invoices never mix raw amounts
                // and TotalOutstanding is directly comparable to store-currency CreditLimit.
                var balanceInInvoiceStore = paymentStatus.BalanceDueInStoreCurrency
                    ?? ResolveStoreCurrencyAmount(paymentStatus.BalanceDue, invoice, invoiceStoreCurrency);
                var balanceInStore = ConvertToReportingCurrency(balanceInInvoiceStore, invoiceStoreCurrency, fx);
                if (balanceInStore <= 0m) continue;

                totalOutstanding += balanceInStore;
                invoiceCount++;

                if (invoice.DueDate.HasValue)
                {
                    if (invoice.DueDate.Value < now)
                    {
                        totalOverdue += balanceInStore;
                        overdueCount++;
                    }

                    if (nextDueDate == null || invoice.DueDate.Value < nextDueDate)
                    {
                        nextDueDate = invoice.DueDate.Value;
                    }
                }
            }

            summaries[customerId] = new OutstandingBalanceDto
            {
                TotalOutstanding = totalOutstanding,
                TotalOverdue = totalOverdue,
                InvoiceCount = invoiceCount,
                OverdueCount = overdueCount,
                NextDueDate = nextDueDate,
                CurrencyCode = storeCurrencyCode,
                CreditLimit = customer?.CreditLimit
            };
        }

        fx.LogSkipped(logger, "Customer outstanding balances");
        return summaries;
    }

    /// <inheritdoc />
    public async Task<PaginatedList<OrderListItemDto>> GetOutstandingInvoicesPagedAsync(
        OutstandingInvoicesQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        // Normalize pagination
        if (parameters.Page < 1) parameters.Page = 1;
        if (parameters.PageSize < 1) parameters.PageSize = 50;
        if (parameters.PageSize > 200) parameters.PageSize = 200;

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled);

            // Filter by customer if specified
            if (parameters.CustomerId.HasValue)
            {
                query = query.Where(i => i.CustomerId == parameters.CustomerId.Value);
            }

            // Filter by account customers only via SQL EXISTS (no IN-clause parameter cap)
            if (parameters.AccountCustomersOnly)
            {
                query = query.Where(i => db.Customers.Any(c => c.Id == i.CustomerId && c.HasAccountTerms));
            }

            // Filter by due within days
            if (parameters.DueWithinDays.HasValue)
            {
                var cutoffDate = now.AddDays(parameters.DueWithinDays.Value);
                query = query.Where(i => i.DueDate.HasValue && i.DueDate.Value <= cutoffDate);
            }

            // Search filter
            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var searchTerm = parameters.Search.Trim().ToLower();
                query = query.Where(i =>
                    i.InvoiceNumber.ToLower().Contains(searchTerm) ||
                    i.BillingAddress.Name != null && i.BillingAddress.Name.ToLower().Contains(searchTerm) ||
                    i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower().Contains(searchTerm));
            }

            // Push unsettled-invoice filtering into SQL using double aggregates (SQLite & SQL Server compatible)
            // matching IsInvoiceSettledOrRefunded / CalculatePaymentStatus semantics (only Captured payments count as paid).
            const double eps = 0.00001;
            var paymentTotalsByInvoice = db.Payments
                .AsNoTracking()
                .Where(p => p.PaymentSuccess &&
                            ((p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured) ||
                             p.PaymentType == PaymentType.Refund ||
                             p.PaymentType == PaymentType.PartialRefund ||
                             p.PaymentType == PaymentType.Chargeback))
                .Select(p => new
                {
                    p.InvoiceId,
                    PaidAmount = p.PaymentType == PaymentType.Payment ? (double)p.Amount : 0.0,
                    RefundAmount = p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund
                        ? Math.Abs((double)p.Amount)
                        : 0.0,
                    ChargebackAmount = p.PaymentType == PaymentType.Chargeback
                        ? Math.Abs((double)p.Amount)
                        : 0.0
                })
                .GroupBy(p => p.InvoiceId)
                .Select(g => new
                {
                    InvoiceId = g.Key,
                    TotalPaid = g.Sum(x => x.PaidAmount),
                    TotalRefunded = g.Sum(x => x.RefundAmount),
                    TotalChargedBack = g.Sum(x => x.ChargebackAmount)
                });

            var outstandingQuery =
                from i in query
                join pt in paymentTotalsByInvoice on i.Id equals pt.InvoiceId into ptJoin
                from pt in ptJoin.DefaultIfEmpty()
                let totalPaid = (double?)pt.TotalPaid ?? 0.0
                let totalRefunded = (double?)pt.TotalRefunded ?? 0.0
                let totalChargedBack = (double?)pt.TotalChargedBack ?? 0.0
                let netPaid = totalPaid - totalRefunded - totalChargedBack
                where (double)i.Total > eps &&
                      totalChargedBack <= eps &&
                      totalPaid < (double)i.Total - eps &&
                      !(totalRefunded > eps && netPaid <= eps)
                select i;

            // Overdue filter (every outstanding invoice already has BalanceDue > 0)
            if (parameters.OverdueOnly == true)
            {
                outstandingQuery = outstandingQuery.Where(i => i.DueDate.HasValue && i.DueDate.Value < now);
            }
            else if (parameters.OverdueOnly == false)
            {
                outstandingQuery = outstandingQuery.Where(i => !i.DueDate.HasValue || i.DueDate.Value >= now);
            }

            var totalCount = await outstandingQuery.CountAsync(cancellationToken);
            if (totalCount == 0)
            {
                return new PaginatedList<OrderListItemDto>([], 0, parameters.Page, parameters.PageSize);
            }

            var isDescending = string.Equals(parameters.SortDirection, "desc", StringComparison.OrdinalIgnoreCase);
            var isSqlite = db.Database.IsSqlite();

            IOrderedQueryable<Invoice> sortedQuery = parameters.SortBy?.ToLowerInvariant() switch
            {
                "total" => isDescending
                    ? (isSqlite
                        ? outstandingQuery.OrderByDescending(i => i.TotalInStoreCurrency.HasValue
                            ? (double)i.TotalInStoreCurrency.Value
                            : (i.PricingExchangeRate.HasValue && (double)i.PricingExchangeRate.Value > 0d
                                ? (double)i.Total * (double)i.PricingExchangeRate.Value
                                : (double)i.Total))
                        : outstandingQuery.OrderByDescending(i => i.TotalInStoreCurrency ?? (i.PricingExchangeRate.HasValue && i.PricingExchangeRate.Value > 0m ? i.Total * i.PricingExchangeRate.Value : i.Total)))
                    : (isSqlite
                        ? outstandingQuery.OrderBy(i => i.TotalInStoreCurrency.HasValue
                            ? (double)i.TotalInStoreCurrency.Value
                            : (i.PricingExchangeRate.HasValue && (double)i.PricingExchangeRate.Value > 0d
                                ? (double)i.Total * (double)i.PricingExchangeRate.Value
                                : (double)i.Total))
                        : outstandingQuery.OrderBy(i => i.TotalInStoreCurrency ?? (i.PricingExchangeRate.HasValue && i.PricingExchangeRate.Value > 0m ? i.Total * i.PricingExchangeRate.Value : i.Total))),
                "customer" => isDescending
                    ? outstandingQuery.OrderByDescending(i => i.BillingAddress.Name ?? i.BillingAddress.Email)
                    : outstandingQuery.OrderBy(i => i.BillingAddress.Name ?? i.BillingAddress.Email),
                "invoicenumber" => isDescending
                    ? outstandingQuery.OrderByDescending(i => i.InvoiceNumber)
                    : outstandingQuery.OrderBy(i => i.InvoiceNumber),
                _ => isDescending
                    ? outstandingQuery
                        .OrderBy(i => i.DueDate.HasValue ? 0 : 1)
                        .ThenByDescending(i => i.DueDate ?? i.DateCreated)
                    : outstandingQuery
                        .OrderBy(i => i.DueDate.HasValue ? 0 : 1)
                        .ThenBy(i => i.DueDate ?? i.DateCreated)
            };

            var pagedIds = await sortedQuery
                .Skip((parameters.Page - 1) * parameters.PageSize)
                .Take(parameters.PageSize)
                .Select(i => i.Id)
                .ToListAsync(cancellationToken);

            if (pagedIds.Count == 0)
            {
                return new PaginatedList<OrderListItemDto>([], totalCount, parameters.Page, parameters.PageSize);
            }

            // Hydrate full entity graph ONLY for the current page using split queries
            var hydratedInvoices = await db.Invoices
                .AsNoTracking()
                .Include(i => i.Payments)
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.LineItems)
                .AsSplitQuery()
                .Where(i => pagedIds.Contains(i.Id))
                .ToListAsync(cancellationToken);

            var invoiceLookup = hydratedInvoices.ToDictionary(i => i.Id);
            var paged = new List<OrderListItemDto>(pagedIds.Count);
            foreach (var id in pagedIds)
            {
                if (!invoiceLookup.TryGetValue(id, out var invoice))
                {
                    continue;
                }

                var invoiceStoreCurrency = ResolveInvoiceStoreCurrency(invoice, effectiveStoreCurrency);
                var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                    StoreCurrencyCode = invoiceStoreCurrency
                });

                paged.Add(MapOutstandingInvoice(invoice, paymentStatus, now));
            }

            return new PaginatedList<OrderListItemDto>(paged, totalCount, parameters.Page, parameters.PageSize);
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Calculates days until due date from now.
    /// </summary>
    private static int? CalculateDaysUntilDue(DateTime? dueDate, DateTime now)
        => dueDate.HasValue ? (int)(dueDate.Value.Date - now.Date).TotalDays : null;

    private static bool IsOverdue(Invoice invoice, PaymentStatusDetails paymentStatus, DateTime now)
        => invoice.DueDate.HasValue &&
           invoice.DueDate.Value < now &&
           paymentStatus.Status is not (InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack) &&
           paymentStatus.TotalChargedBack <= 0m &&
           paymentStatus.BalanceDue > 0;

    private OrderListItemDto MapOutstandingInvoice(Invoice invoice, PaymentStatusDetails paymentStatus, DateTime now)
    {
        var isOverdue = IsOverdue(invoice, paymentStatus, now);
        var daysUntilDue = CalculateDaysUntilDue(invoice.DueDate, now);

        return new OrderListItemDto
        {
            Id = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            DateCreated = invoice.DateCreated,
            CustomerName = invoice.BillingAddress.Name ?? invoice.BillingAddress.Email ?? "",
            Channel = invoice.Channel,
            SourceType = invoice.Source?.Type,
            SourceName = invoice.Source?.SourceName ?? invoice.Source?.DisplayName,
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            StoreCurrencyCode = invoice.StoreCurrencyCode,
            StoreCurrencySymbol = currencyService.GetCurrency(invoice.StoreCurrencyCode).Symbol,
            Total = invoice.Total,
            TotalInStoreCurrency = invoice.TotalInStoreCurrency,
            BalanceDue = paymentStatus.BalanceDue,
            BalanceDueInStoreCurrency = paymentStatus.BalanceDueInStoreCurrency,
            IsMultiCurrency = !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase),
            PaymentStatus = paymentStatus.Status,
            PaymentStatusDisplay = paymentStatus.StatusDisplay,
            PaymentStatusCssClass = paymentStatus.Status.GetPaymentStatusCssClass(),
            FulfillmentStatus = (invoice.Orders ?? []).GetFulfillmentStatus(),
            IsCancelled = invoice.IsCancelled,
            ItemCount = invoice.Orders?
                .SelectMany(o => o.LineItems ?? [])
                .Where(li => li.LineItemType is not (LineItemType.Discount or LineItemType.PaymentFee))
                .Sum(li => li.Quantity) ?? 0,
            DueDate = invoice.DueDate,
            IsOverdue = isOverdue,
            DaysUntilDue = daysUntilDue,
            MaxRiskScore = paymentStatus.MaxRiskScore,
            MaxRiskScoreSource = paymentStatus.MaxRiskScoreSource,
            RiskLevel = paymentStatus.RiskLevel
        };
    }

    private static bool IsSettledStatementPayment(Payment payment)
        => payment.PaymentSuccess &&
           (payment.PaymentType != PaymentType.Payment || payment.CaptureStatus == PaymentCaptureStatus.Captured);

    private static string ResolveInvoiceStoreCurrency(Invoice invoice, string fallbackStoreCurrency)
        => string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? fallbackStoreCurrency
            : invoice.StoreCurrencyCode;

    /// <summary>
    /// True when the invoice's amounts can be expressed in the reporting currency: its store currency has a rate
    /// to the reporting currency, and a foreign-currency invoice carries a locked rate or store-currency total.
    /// </summary>
    private static bool CanConvertToReportingCurrency(
        Invoice invoice,
        string invoiceStoreCurrency,
        ReportingCurrencyConverter fx)
        => fx.GetRate(invoiceStoreCurrency).HasValue && HasStoreCurrencyAmounts(invoice, invoiceStoreCurrency);

    private static bool HasStoreCurrencyAmounts(Invoice invoice, string invoiceStoreCurrency)
        => string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
           string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase) ||
           invoice.PricingExchangeRate is > 0m ||
           invoice.TotalInStoreCurrency.HasValue;

    private List<Invoice> ExcludeUnconvertibleInvoices(
        List<Invoice> invoices,
        string fallbackStoreCurrency,
        ReportingCurrencyConverter fx)
    {
        List<Invoice> convertible = new(invoices.Count);
        foreach (var invoice in invoices)
        {
            var invoiceStoreCurrency = ResolveInvoiceStoreCurrency(invoice, fallbackStoreCurrency);
            if (CanConvertToReportingCurrency(invoice, invoiceStoreCurrency, fx))
            {
                convertible.Add(invoice);
            }
            else
            {
                RecordUnconvertibleInvoice(invoice, invoiceStoreCurrency, fx, invoice.Total);
            }
        }

        return convertible;
    }

    // Tallies an excluded invoice against the missing conversion step, for the report's warning.
    private void RecordUnconvertibleInvoice(
        Invoice invoice,
        string invoiceStoreCurrency,
        ReportingCurrencyConverter fx,
        decimal presentmentAmount)
    {
        if (HasStoreCurrencyAmounts(invoice, invoiceStoreCurrency))
        {
            fx.RecordSkipped(
                invoiceStoreCurrency,
                fx.ReportingCurrencyCode,
                ResolveStoreCurrencyAmount(presentmentAmount, invoice, invoiceStoreCurrency));
        }
        else
        {
            fx.RecordSkipped(invoice.CurrencyCode, invoiceStoreCurrency, presentmentAmount);
        }
    }

    // Callers only pass amounts of invoices that passed CanConvertToReportingCurrency, so a rate is available.
    private static decimal ConvertToReportingCurrency(
        decimal amount,
        string? sourceStoreCurrency,
        ReportingCurrencyConverter fx)
        => fx.Convert(amount, sourceStoreCurrency) ?? 0m;

    private decimal ResolveStoreCurrencyAmount(decimal presentmentAmount, Invoice invoice, string storeCurrencyCode)
    {
        var invoiceStoreCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? storeCurrencyCode
            : invoice.StoreCurrencyCode;
        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return currencyService.Round(presentmentAmount, invoiceStoreCurrency);
        }

        if (invoice.PricingExchangeRate is > 0m)
        {
            return currencyService.Round(presentmentAmount * invoice.PricingExchangeRate.Value, invoiceStoreCurrency);
        }

        return currencyService.Round(presentmentAmount, invoiceStoreCurrency);
    }

    #endregion
}
