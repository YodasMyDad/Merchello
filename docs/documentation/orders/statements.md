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

## Generating Statement Data and PDFs

Pass [`GenerateStatementParameters`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Parameters/GenerateStatementParameters.cs) to `GetStatementDataAsync()` or `GenerateStatementPdfAsync()`:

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

- **PDF rendering:** uses `IPdfService` (PdfSharp), pulling store branding (`Name`, `Address`) from `IMerchelloStoreSettingsService` (falling back to `MerchelloSettings.Store`), and renders customer details, summary boxes (opening balance, closing balance, credit limit), transaction table, and an **Aging Summary** table whenever `statement.Aging.Total > 0`.
- **Admin API:** `GET /umbraco/api/v1/customers/{id}/statement?periodStart=...&periodEnd=...` downloads the generated PDF.

## Statement Data Structure

`CustomerStatementDto` fields:

| Property | Description |
| --- | --- |
| `CustomerId`, `CustomerName`, `CustomerEmail`, `BillingAddress` | Customer details (`BillingAddress` taken from most recent invoice) |
| `StatementDate`, `PeriodStart`, `PeriodEnd` | Generation timestamp and covered date window |
| `OpeningBalance`, `ClosingBalance` | Unpaid balance entering and leaving the period |
| `Lines` | Chronological `List<StatementLineDto>` (`Date`, `Type`, `Reference`, `Description`, `Debit`, `Credit`, `Balance`) |
| `Aging` | Built-in `StatementAgingDto` (`Current` 0–30d, `ThirtyPlus` 31–60d, `SixtyPlus` 61–90d, `NinetyPlus` >90d, `Total`) |
| `CurrencyCode`, `PaymentTermsDays`, `CreditLimit` | Statement currency and customer account terms |

### Balance and Aging Math

Deleted and cancelled invoices are excluded.

- **Opening balance:** sum of `(invoice.Total - successful payments before PeriodStart)` across invoices created before `PeriodStart`.
- **Running balance:** all period invoices (debit: `+Total`), successful payments (credit: `-Amount`), and refunds (`PaymentType.Refund`/`PartialRefund`, debit: `+|Amount|`) sorted chronologically.
- **Aging buckets:** computed per invoice using `IPaymentService.CalculatePaymentStatus()` against `invoice.DueDate ?? invoice.DateCreated`.

## Outstanding Invoices and Credit Status

All outstanding-balance methods evaluate each invoice via `IPaymentService.CalculatePaymentStatus()` so totals match invoice detail views:

```csharp
// Outstanding invoices for one customer, sorted by due date
var outstanding = await statementService.GetOutstandingInvoicesForCustomerAsync(customerId, ct);

// Summary: TotalOutstanding, TotalOverdue, InvoiceCount, OverdueCount, NextDueDate,
// CreditLimit, CreditLimitExceeded, AvailableCredit, CreditUtilizationPercent, CreditWarningLevel
var summary = await statementService.GetOutstandingBalanceAsync(customerId, ct);

// Paged outstanding invoices across customers (AccountCustomersOnly defaults to true; max PageSize = 200)
var paged = await statementService.GetOutstandingInvoicesPagedAsync(
    new OutstandingInvoicesQueryParameters
    {
        Page = 1,
        PageSize = 50,
        AccountCustomersOnly = true,
        OverdueOnly = true,
        SortBy = "dueDate",      // dueDate | total | customer | invoiceNumber
        SortDirection = "asc"    // asc | desc
    },
    ct);
```

Additional `OutstandingInvoicesQueryParameters` filters: `CustomerId`, `DueWithinDays`, `Search`.

**Admin API endpoints:**
- `GET /umbraco/api/v1/customers/{id}/outstanding` → `OutstandingBalanceDto`
- `GET /umbraco/api/v1/customers/{id}/outstanding/invoices` → `List<OrderListItemDto>`
- `GET /umbraco/api/v1/orders/outstanding` → paged `OutstandingOrdersPageDto`

For simple unpaid filtering inside general order queries, use `InvoiceQueryParameters.PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid`.

## Related

- [Orders Overview](orders-overview.md) — invoice hierarchy and querying
- [Payment System Overview](../payments/payment-system-overview.md) — `CalculatePaymentStatus` source of truth
- [Payment Links & Invoice Reminders](../payments/payment-links.md) — automated due-soon and overdue follow-ups
- [PDF Generation](../advanced/pdf-generation.md) — underlying PdfSharp `IPdfService` rendering pipeline
