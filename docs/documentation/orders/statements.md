---
description: Generate B2B customer statements, aged debtor summaries, PDF exports, and outstanding balance reports using IStatementService.
---

# Customer Statements

For B2B account customers, [`IStatementService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/IStatementService.cs) generates chronological transaction statements, aged debtor breakdowns, PDF exports, and outstanding balance summaries.

```text
STATEMENT - Jane's Hardware Ltd (01/01/2026 - 31/03/2026)
Opening Balance:                                     250.00
Date   Type         Reference   Debit   Credit      Balance
15/01  Invoice      INV-0089   430.00                680.00
22/01  Payment      INV-0089            250.00       430.00
01/02  Invoice      INV-0102   280.00                710.00
05/02  Payment      INV-0102            280.00       430.00
10/03  Refund       INV-0102    50.00                480.00
10/03  Credit Note  INV-0102             50.00       430.00
Closing Balance:                                     430.00
```

## Generating Statement Data & PDFs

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
- **Orders of somebody else:** An order that was placed without signing in, with an email address that was not exactly the customer's at that time (`jo@straße.example` is not `jo@strasse.example`), is not on the statement, because it may be another person's. A later change of the customer's address has no effect. Staff see how many invoices were left out after the download; the PDF does not mention them. In code the number is `statement.OmittedInvoiceCount` (also returned by `GenerateStatementAsync()`), and the admin API sends it in the `X-Merchello-Statement-Omitted-Invoices` header. The outstanding balance, the credit limit and `GetOutstandingInvoicesForCustomerAsync()` leave out the same invoices. The list of all outstanding invoices still shows them, so that staff can collect them.

## Credit Limit

The credit limit of an account customer is compared with what the customer owes **in one store**. In a shop with several stores, each store counts only its own unpaid invoices, so the customer can use the full limit once in every store. The statement works the same way: it has the invoices of the store you are in. When the limit is meant for the whole company, set a lower one that fits the number of stores the customer buys from.

## `CustomerStatementDto` & Balance Math

| Property | Description |
|----------|-------------|
| `CustomerId`, `CustomerName`, `CustomerEmail`, `BillingAddress` | Customer details (`BillingAddress` from most recent invoice) |
| `StatementDate`, `PeriodStart`, `PeriodEnd` | Generation timestamp and covered window |
| `OpeningBalance`, `ClosingBalance` | What is due at the start and the end of the period, less what was paid too much. A statement opens with the closing balance of the one before |
| `Lines` | Chronological `List<StatementLineDto>` (`Date`, `Type`, `Reference`, `Description`, `Debit`, `Credit`, `Balance`) |
| `Aging` | `StatementAgingDto` (`Current` 0–30d, `ThirtyPlus` 31–60d, `SixtyPlus` 61–90d, `NinetyPlus` >90d, `Total`) |
| `CurrencyCode`, `PaymentTermsDays`, `CreditLimit` | Statement currency and account terms (`CreditLimitCurrencyCode` carries the store reporting currency) |
| `OmittedInvoiceCount` | Invoices left out because they may be somebody else's (for staff only) |

Deleted and cancelled invoices are excluded, and only settled payments are included (uncaptured **`Authorized`** and **`Voided`** payments are excluded):

- **Opening balance:** what was due as of `PeriodStart` on invoices from before it, less what was paid too much. Settled, fully refunded, and charged-back invoices count as zero.
- **Running balance:** period invoices (`Invoice`, debit: `+Total`), captured payments (`Payment`, credit: `-Amount`), refunds (`Refund`, debit: `+|Amount|`), and lost chargebacks (`Chargeback`, debit: `+|Amount|`), sorted chronologically.
- **Closing balance:** always what the invoices say is due. A refund on an invoice with nothing due is not owed again, so a **`Credit Note`** takes it off (for a chargeback a **`Dispute Adjustment`**). When the customer then pays once more, a **`Credit Reversal`** takes that credit back. What staff add to the order later is due. A refund on an invoice that still had a balance due is due again and gets no credit note, unless everything was refunded. A **`Rounding`** line takes off the last digits that a payment provider cannot charge.
- **Mixed-currency statements:** When a customer's invoices span multiple currencies, `GetStatementDataAsync()` renders the entire statement in the store's reporting currency (converting via stored `*InStoreCurrency` amounts and `ReportingCurrencyConverter`; any invoice that cannot be converted is omitted as a whole rather than mixed 1:1).
- **Aging buckets:** evaluated per invoice via `IPaymentService.CalculatePaymentStatus()` against `invoice.DueDate ?? invoice.DateCreated`.

## Outstanding Invoices & Credit Status

All outstanding-balance methods evaluate invoices through `IPaymentService.CalculatePaymentStatus()`:

```csharp
var outstanding = await statementService.GetOutstandingInvoicesForCustomerAsync(customerId, ct); // sorted by due date
var summary = await statementService.GetOutstandingBalanceAsync(customerId, ct);
// TotalOutstanding, TotalOverdue, InvoiceCount, OverdueCount, NextDueDate,
// CreditLimit, CreditLimitExceeded, AvailableCredit, CreditUtilizationPercent, CreditWarningLevel

// Batch lookup across multiple customers in a single store-currency query
var batchSummaries = await statementService.GetOutstandingBalancesAsync([customerId1, customerId2], ct);
// Dictionary<Guid, OutstandingBalanceDto>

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

- [Orders Overview](orders-overview.md) · [Custom Statuses, Documents & PDF Generation](custom-statuses-and-documents.md#pdf-generation-ipdfservice)
- [Payment System Overview](../payments/payment-system-overview.md) · [Payment Links & Invoice Reminders](../payments/payment-links.md)
