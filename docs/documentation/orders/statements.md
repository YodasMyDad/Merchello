---
description: Generate B2B customer statements, aged debtor summaries, PDF exports, and outstanding balance reports using IStatementService.
---

# Customer Statements

For B2B account customers, [`IStatementService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/IStatementService.cs) generates chronological transaction statements, aged debtor breakdowns, PDF exports, and outstanding balance summaries.

```text
STATEMENT - Jane's Hardware Ltd (01/01/2026 - 31/03/2026)
Opening Balance:                               250.00
Date   Type     Reference   Debit   Credit    Balance
15/01  Invoice  INV-0089   430.00              680.00
22/01  Payment  INV-0089            250.00     430.00
01/02  Invoice  INV-0102   280.00              710.00
10/03  Refund   INV-0102    50.00              760.00
Closing Balance:                               760.00
```

## Generating Statement Data &amp; PDFs

```csharp
var parameters = new GenerateStatementParameters
{
    CustomerId = customerId,
    PeriodStart = new DateTime(2026, 1, 1), // null = all history
    PeriodEnd = new DateTime(2026, 3, 31),  // null = DateTime.UtcNow
    CompanyName = "Acme Ltd",               // optional PDF header override
    CompanyAddress = "1 Main St"            // optional PDF header override
};

var statement = await statementService.GetStatementDataAsync(parameters, ct);
var pdfBytes = await statementService.GenerateStatementPdfAsync(parameters, ct);
```

- **PDF rendering:** Uses `IPdfService` (PDFsharp), reading store branding (`Name`, `Address`) from `IMerchelloStoreSettingsService` (fallback `MerchelloSettings.Store`), and renders customer details, summary boxes (opening balance, closing balance, credit limit), transaction table, and an **Aging Summary** table whenever `statement.Aging.Total > 0`.
- **Admin API:** `GET /umbraco/api/v1/customers/{id}/statement?periodStart=...&periodEnd=...` downloads the PDF.

## `CustomerStatementDto` &amp; Balance Math

| Property | Description |
|----------|-------------|
| `CustomerId`, `CustomerName`, `CustomerEmail`, `BillingAddress` | Customer details (`BillingAddress` from most recent invoice) |
| `StatementDate`, `PeriodStart`, `PeriodEnd` | Generation timestamp and covered window |
| `OpeningBalance`, `ClosingBalance` | Unpaid balance entering and leaving the period |
| `Lines` | Chronological `List<StatementLineDto>` (`Date`, `Type`, `Reference`, `Description`, `Debit`, `Credit`, `Balance`) |
| `Aging` | `StatementAgingDto` (`Current` 0–30d, `ThirtyPlus` 31–60d, `SixtyPlus` 61–90d, `NinetyPlus` >90d, `Total`) |
| `CurrencyCode`, `PaymentTermsDays`, `CreditLimit` | Statement currency and account terms |

Deleted and cancelled invoices are excluded:
- **Opening balance:** sum of `(invoice.Total - successful payments before PeriodStart)` for invoices created before `PeriodStart`.
- **Running balance:** period invoices (debit: `+Total`), successful payments (credit: `-Amount`), and refunds (`PaymentType.Refund`/`PartialRefund`, debit: `+|Amount|`) sorted chronologically.
- **Aging buckets:** evaluated per invoice via `IPaymentService.CalculatePaymentStatus()` against `invoice.DueDate ?? invoice.DateCreated`.

## Outstanding Invoices &amp; Credit Status

All outstanding-balance methods evaluate invoices through `IPaymentService.CalculatePaymentStatus()`:

```csharp
var outstanding = await statementService.GetOutstandingInvoicesForCustomerAsync(customerId, ct); // sorted by due date
var summary = await statementService.GetOutstandingBalanceAsync(customerId, ct);
// TotalOutstanding, TotalOverdue, InvoiceCount, OverdueCount, NextDueDate,
// CreditLimit, CreditLimitExceeded, AvailableCredit, CreditUtilizationPercent, CreditWarningLevel

var paged = await statementService.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters
{
    Page = 1, PageSize = 50,             // max PageSize = 200
    AccountCustomersOnly = true,         // default true
    OverdueOnly = true,
    SortBy = "dueDate",                  // dueDate | total | customer | invoiceNumber
    SortDirection = "asc"                // asc | desc
    // Also supports: CustomerId, DueWithinDays, Search
}, ct);
```

- **Admin API:** `GET /umbraco/api/v1/customers/{id}/outstanding` (`OutstandingBalanceDto`), `GET /umbraco/api/v1/customers/{id}/outstanding/invoices` (`List<OrderListItemDto>`), `GET /umbraco/api/v1/orders/outstanding` (`OutstandingOrdersPageDto`).
- For unpaid filtering in general order queries, use `InvoiceQueryParameters.PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid`.

## Related Guides

- [Orders Overview](orders-overview.md) · [Custom Statuses, Documents &amp; PDF Generation](custom-statuses-and-documents.md#pdf-generation-ipdfservice)
- [Payment System Overview](../payments/payment-system-overview.md) · [Payment Links &amp; Invoice Reminders](../payments/payment-links.md)
