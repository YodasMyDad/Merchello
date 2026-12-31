---
description: Merchello reporting and analytics API reference covering store-currency KPIs, multi-granularity time series, COGS/margin breakdowns, tax liability, product performance, dimensional sales, payment/FX reconciliation, inventory valuation, customer LTV/cohorts, and streaming CSV/XLSX exports.
---

# Reporting and Analytics

Merchello's reporting layer runs through three services registered in DI:

- [`IReportingService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/Interfaces/IReportingService.cs) ([implementation](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/ReportingService.cs)) — KPI summaries, sparklines, multi-granularity sales & AOV time series, sales/COGS/profit breakdowns, order/dashboard stats, and invoice CSV export rows.
- [`IFinancialReportingService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/Interfaces/IFinancialReportingService.cs) ([implementation](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/FinancialReportingService.cs)) — Best Sellers, Tax Liability, Product & SKU Performance (with RMA return rates), 12-Dimension Sales Breakdown (including UTM Source, Source / Medium, Campaign, and Referrer attribution), Payment/Dispute/Settlement FX Reconciliation, Inventory Valuation/Sell-Through/Dead Stock, and Customer LTV Percentiles & Monthly Cohort Retention.
- [`IReportExportService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/Interfaces/IReportExportService.cs) ([implementation](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/ReportExportService.cs)) — Streaming UTF-8 BOM CSV and dependency-free OpenXML `.xlsx` workbook exports with formula-injection neutralization.

All monetary values normalize to **store currency** (using locked `*InStoreCurrency` fields and `ReportingCurrencyConverter` across stores/currencies — never silently assuming 1:1 FX when no rate exists). Backoffice endpoints live under `/umbraco/api/v1` on [`ReportingApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ReportingApiController.cs) (protected by `Merchello.Reports.Read`) and [`OrdersApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/OrdersApiController.cs).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-analytics/edit/analytics</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Analytics Dashboard](../assets/screenshots/backoffice-analytics.png){ loading=lazy }

<figcaption><strong>Analytics Subtree &amp; Overview:</strong> Overview dashboard on the root plus 6 expandable specialist report workspaces in the sidebar (Tax liability, Products &amp; SKUs, Sales breakdown, Payments &amp; FX, Inventory, Customers &amp; cohorts) sharing persistent date/comparison filters, COGS &amp; gross profit margin breakdowns, Best Sellers, and one-click CSV/XLSX downloads.</figcaption>
</figure>

## Period Comparison (`compareMode`) & Granularity (`granularity`)

Summary, breakdown, and `-with-totals` time series endpoints accept `startDate`, `endDate`, `compareMode` ([`CompareMode.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/Parameters/CompareMode.cs)), optional `comparisonStartDate`/`comparisonEndDate`, and optional `granularity` ([`TimeSeriesGranularity.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/Parameters/TimeSeriesGranularity.cs)):

| `compareMode` | Behavior |
| --- | --- |
| `Previous` *(default)* | Preceding period of equal length |
| `PreviousYear` | Same calendar dates one year earlier |
| `Custom` | Explicit `comparisonStartDate` and `comparisonEndDate` (falls back to `Previous` if omitted) |
| `None` | Disables comparison (deltas return `0` or `null`) |

| `granularity` | Bucketing Behavior |
| --- | --- |
| `Auto` | `Hourly` for 1-day ranges (`Today`), `Daily` for 2–90 days, `Weekly` for 91–365 days, `Monthly` for >365 days |
| `Hourly` | 24 UTC hour buckets per day (clamps to `Daily` if range exceeds 31 days; also drives hourly KPI sparklines) |
| `Daily` | Calendar day buckets (UTC) — also the legacy default when `granularity` is omitted |
| `Weekly` | Monday-anchored 7-day buckets |
| `Monthly` | Calendar month buckets |

!!! warning "Date Range & Parameter Validation (`400 Bad Request`)"
    Every `/umbraco/api/v1/reporting/*` endpoint validates parameters strictly and returns **`400 Bad Request`** (`{ "error": "..." }`) rather than silently clamping when `endDate < startDate`, `(endDate - startDate) > 730 days`, a custom comparison range is reversed or exceeds 730 days, `startDate` is too early for `compareMode`, or `compareMode`/`granularity`/`format`/`groupBy`/`dimension`/`filter`/`reportType` is invalid.

## KPI Summary & Sales Breakdown

```http
GET /umbraco/api/v1/reporting/summary?startDate=2026-12-16&endDate=2026-12-16&compareMode=Previous&granularity=Auto
GET /umbraco/api/v1/reporting/breakdown?startDate=2026-11-17&endDate=2026-12-16&compareMode=Previous
```

- **`/reporting/summary`** returns `AnalyticsSummaryDto`: `GrossSales`, `ReturningCustomerRate`, `OrdersFulfilled`, `TotalOrders`, percentage deltas (`*Change`), and daily or hourly sparklines (`*Sparkline`).
- **`/reporting/breakdown`** returns `SalesBreakdownDto` (plus optional `?format=csv|xlsx`):

| Field | Calculation |
| --- | --- |
| `GrossSales` | Sum of ex-VAT invoice subtotals (store currency), without gift cards that were sold |
| `Discounts` | Sum of ex-VAT invoice discounts |
| `Returns` | Absolute sum of successful refunds, partial refunds, lost chargebacks (`PaymentType.Chargeback`), store-credit RMA settlements, and restocking-fee adjustments attributed by payment/return date |
| `NetSales` | `GrossSales - Discounts - Returns` |
| `ShippingCharges` | Sum of ex-VAT order shipping costs |
| `PaymentFees` | Sum of payment method fees |
| `ReturnFees` | Retained restocking fees on completed returns |
| `Taxes` | Sum of invoice taxes |
| `TotalSales` | `NetSales + ShippingCharges + PaymentFees + Taxes + ReturnFees` |
| `TotalCost` | COGS across `Product`, `Addon`, and `Custom` line items (`CostInStoreCurrency * Quantity`) |
| `GrossProfit` | `NetSales - TotalCost` |
| `GrossProfitMargin` | `(GrossProfit / NetSales) * 100` (`GrossProfitMarginChange` is percentage-point delta `pp`) |
| `GiftCardsSold` | What customers paid for gift cards, less the cards that were refunded. It is in none of the figures above |

!!! note "Gift cards"
    Selling a gift card is not a sale yet: the shop owes the customer goods. The sale is the order that is paid with the card, and tax is due then. So a sold card is not in the sales, the profit, the average order value or the tax report, and has its own figure, *Gift cards sold*. That figure is what customers paid for the cards: a discount on a card is taken off there, and not from the sales. An order with only gift cards still counts as an order. In the payment report, money paid with a gift card is not in *Net collected*, because the shop got it when it sold the card. It is shown next to it as *Gift cards redeemed*.

    - **Discounts:** a discount on an order with a card stays in *Discounts* in full. The card can be spent for its full value, so the discount on it is a cost.
    - **Refunds:** a refund does not say what it was for. A return is always for goods. A refund of exactly the price of cards is for these cards. Any other refund is for the goods first, and for the cards when more was refunded.
    - **Expired cards:** the rest of a card that expires is in no report. Look at it with your accountant.
    - **Customers:** the customer value report, the customer list and segments do not count gift cards that a customer bought either. They count the orders that are paid with them. Somebody who only bought gift cards is not in the customer value report yet.
    - **Products:** the discount of an order is spread over all its lines, also over a gift card. The share of the card is not in the product report.

!!! note "Refunds of a lowered order"
    When staff take something off a paid order, its sales and tax go down with the order total. Paying the difference back does not lower them again: only the part of the refunds above *amount paid minus order total* counts as a return. This also goes for an order that was paid twice. Example: an order of 120 is paid, staff lower it to 60 and refund 84. The reports show sales of 60 and a return of 24. Money above the order total is matched with refunds made on the order first, then with returns (RMA) and store credit, then with lost disputes, oldest first. All sales and tax reports, their exports, the customer value reports and the customer spend in lists and segments use this rule. The payment reconciliation report shows every refund in full, because it follows the money.

!!! note "Earlier months can change"
    The reports use what is known about an order today. A later payment, edit or refund can therefore change the figures of an earlier month. Example: an order is paid in January and refunded in February, so February has a return. In April the customer pays again. The shop then keeps the money for the whole order, and the return disappears from February. Export the figures of a month when you close it, if you need to keep them.

## Time Series Data

Prefer the `-with-totals` endpoints. They return `TimeSeriesResultDto` (`DataPoints`, `PeriodTotal`, `ComparisonTotal`, `PercentChange`, `Granularity`) calculated server-side:

```http
GET /umbraco/api/v1/reporting/sales-timeseries-with-totals?startDate=2026-12-16&endDate=2026-12-16&granularity=Auto
GET /umbraco/api/v1/reporting/aov-timeseries-with-totals?startDate=2026-11-17&endDate=2026-12-16&granularity=Weekly
```

Legacy raw point-only endpoints (`/sales-timeseries` and `/aov-timeseries`) remain available for backward compatibility and return `List<TimeSeriesDataPointDto>`.

## Financial & Operational Reports (`IFinancialReportingService`)

Every report below returns a concrete OpenAPI-safe `*ReportDto` (never a closed generic `PaginatedList<T>`), respects active Multi-Store scope (`IStoreContext`), and accepts optional `?format=csv|xlsx` for full-result streaming downloads.

### 1. Best Sellers

```http
GET /umbraco/api/v1/reporting/best-sellers?startDate=2026-11-17&endDate=2026-12-16&take=10
```

Returns `BestSellersReportDto` ranked by units sold with `Sku`, `Name`, `VariantName`, `Vendor`, `UnitsSold`, `OrderCount`, `GrossRevenue`, `Discounts`, `NetRevenue`, `TotalCost`, `GrossProfit`, and `GrossMarginPercent`. (`IReportingService.GetBestSellersAsync()` remains available for existing service callers.)

### 2. Tax Liability Report

```http
GET /umbraco/api/v1/reporting/tax-liability?startDate=2026-11-01&endDate=2026-11-30&countryCode=GB&taxStatus=Taxable
```

Returns `TaxLiabilityReportDto` breaking down `NetSales`, `TaxableSales`, `ExemptSales`, `TaxCollected`, and `GrossTotal` by **Country**, **Region**, **Tax Group**, **Tax Rate**, and **Tax Status** (`Taxable`, `ReverseCharge`, `TaxExempt`, `ZeroRated`), reconciling shipping tax and line-level tax against authoritative `Invoice.Tax`.

### 3. Product & SKU Performance

```http
GET /umbraco/api/v1/reporting/product-performance?startDate=2026-11-01&endDate=2026-11-30&groupBy=Sku&search=jacket&sortBy=netrevenue&sortDir=desc
```

Returns `ProductPerformanceReportDto` grouped by `Sku`, `Product` (`ProductRoot`), `Collection`, or `Vendor`, with `UnitsSold`, `OrderCount`, `GrossRevenue`, `Discounts`, `ReturnsAmount`, `NetRevenue`, `TotalCost`, `GrossProfit`, `GrossMarginPercent`, `UnitsReturned` (from completed RMA `ReturnLineItem`s), and `ReturnRatePercent`.

### 4. Sales by Dimension

```http
GET /umbraco/api/v1/reporting/sales-by-dimension?startDate=2026-11-01&endDate=2026-11-30&dimension=Channel
```

Returns `DimensionalSalesReportDto` sliced across 12 dimensions (`Channel` via `Invoice.Source`, `Store`, `Market`, `Country`, `Currency` with native currency totals, `PaymentProvider`, `DiscountCode` including pooled coupon codes, `Vendor`, plus marketing attribution dimensions `UtmSourceMedium`, `UtmCampaign`, `UtmSource`, and `Referrer`), reporting orders, units, gross/discounts/returns/net/shipping/taxes/total sales, AOV, and `%` share of sales. Legacy or direct orders without attribution roll up into `Direct / None`, `Direct / No Campaign`, or `Direct / Unattributed`.

#### Automatic Marketing & Order Attribution (`OrderAttributionMiddleware` / `IOrderAttributionService`)

[`OrderAttributionMiddleware`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Middleware/OrderAttributionMiddleware.cs) and [`IOrderAttributionService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/IOrderAttributionService.cs) capture UTM parameters (`utm_source`, `utm_medium`, `utm_campaign`, `utm_term`, `utm_content`), ad click IDs (`gclid`, `fbclid`, `ttclid`, `epik`, `msclkid`, `gbraid`, `wbraid`, `dclid`, `yclid`), external referrer URLs (stripped of query strings and fragments), and safe landing-page paths on `GET` storefront page requests into a Data Protection-signed, store-partitioned `HttpOnly` cookie (`Merchello.Attribution`, 30-day lifetime; last non-direct campaign touch wins, skipping `/checkout`, `/account/`, `/reviews/`, `/waitlist/`, `/marketing/`, and sensitive token routes). Attribution stamps automatically onto the `Basket` (`ApplyToBasket`), copies onto the `Invoice` at order creation, displays on **Merchello → Sales → Orders → [Order]**, and powers the `UtmSourceMedium`, `UtmCampaign`, `UtmSource`, and `Referrer` dimensions in **Merchello → Sales → Analytics**.

### 5. Payment, Refund, Dispute & Settlement FX Reconciliation

```http
GET /umbraco/api/v1/reporting/payment-reconciliation?startDate=2026-11-01&endDate=2026-11-30
```

Returns `PaymentReconciliationReportDto` grouped by payment provider and currency with `CapturedAmount` (store + native), `AuthorizedPendingAmount`, `RefundedAmount`, `ChargedBackAmount`, `OpenDisputeAmount`, `NetCollectedAmount`, `ExpectedStoreAmount`, `GrossSettledAmount`, `SettledAmount` (net payout), `ProviderFeesAmount` (`GrossSettledAmount - SettledAmount`), `RealizedFxVariance` (`GrossSettledAmount - ExpectedStoreAmount`), `AveragePricingRate`, and `AverageSettlementRate` (amount-weighted). `GiftCardsRedeemedAmount` is what was paid with gift cards; `NetCollectedAmount` is `0` for them. Payments, refunds and disputes count on the day they happened, also when their invoice was cancelled or deleted later, so the figures match those of the payment provider.

### 6. Inventory Valuation, Sell-Through, Low Stock & Dead Stock

```http
GET /umbraco/api/v1/reporting/inventory-valuation?startDate=2026-11-01&endDate=2026-11-30&filter=DeadStock&deadStockDays=60
```

Returns `InventoryValuationReportDto` across non-digital warehouse stock rows (honoring multi-store catalog & warehouse allow-lists) with `OnHand`, `Reserved`, `Available`, `EffectiveReorderPoint`, `InventoryCostValue` (`OnHand × CostOfGoods`), `InventoryRetailValue`, `UnitsSoldInPeriod`, `SellThroughRatePercent`, `DaysOfInventoryRemaining`, `DaysSinceLastSale`, and health filters (`All`, `LowStock`, `OutOfStock`, `DeadStock`, `Healthy`).

### 7. Customer LTV Percentiles & Monthly Cohort Retention

```http
GET /umbraco/api/v1/reporting/customer-cohorts?startDate=2026-11-01&endDate=2026-11-30&maxCohortMonths=12
```

Returns `CustomerCohortReportDto` with selected-period first-time vs returning customer counts, orders, revenue, and AOV; all-time LTV distribution (`AverageLtv`, `MedianLtv` P50, `P75Ltv`, `P90Ltv`, `AverageOrdersPerCustomer`, `RepeatPurchaseRatePercent`); and a monthly acquisition cohort retention matrix (`M+0` .. `M+N` active counts, retention %, and monthly revenue).

## Streaming CSV & OpenXML XLSX Exports

Append `?format=csv` or `?format=xlsx` to any report endpoint, or call the unified export route directly:

```http
GET /umbraco/api/v1/reporting/export/{reportType}?format=xlsx&startDate=2026-11-01&endDate=2026-11-30
```

Supported `reportType` values: `SalesBreakdown`, `BestSellers`, `TaxLiability`, `ProductPerformance`, `SalesByDimension`, `PaymentReconciliation`, `InventoryValuation`, `CustomerCohorts`.

- **CSV (`text/csv; charset=utf-8`):** Streams the primary worksheet with UTF-8 BOM for Excel compatibility and formula-injection neutralization (`=`, `+`, `-`, `@`, `\t`, `\r`, `\n`, including leading-whitespace payloads). Multi-sheet reports export their primary table in CSV (`Sales Breakdown` for `SalesBreakdown`, `Cohort Retention` for `CustomerCohorts`) and all summary/detail worksheets in XLSX.
- **XLSX (`application/vnd.openxmlformats-officedocument.spreadsheetml.sheet`):** Generated via dependency-free BCL OpenXML (`ZipArchive` + `XmlWriter`) buffered through `FileBufferingWriteStream` (spills to temp file above 1 MB) with frozen header rows, styled totals, numeric cell formatting, UTF-16 supplementary character preservation, and formula-injection sanitization. `SalesBreakdown` exports two sheets (`Sales Breakdown` + `Sales Over Time`) and `CustomerCohorts` exports two sheets (`Cohort Retention` + `LTV & Acquisition Summary`).

## Order Stats, Dashboard Stats & Invoice CSV Export

Exposed on [`OrdersApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/OrdersApiController.cs) (in addition to `MerchelloAuthorizationPolicies.SectionAccessMerchello`):

- **`GET /umbraco/api/v1/orders/stats`** *(requires `MerchelloAuthorizationPolicies.OrdersReadOrReportsRead`: `Merchello.Orders.Read` or `Merchello.Reports.Read`)* → `OrderStatsDto`: `OrdersToday`, `ItemsOrderedToday`, `OrdersFulfilledToday`, `TotalOutstandingValue`, `OutstandingInvoiceCount`, `OverdueInvoiceCount`, `CurrencyCode`.
- **`GET /umbraco/api/v1/orders/dashboard-stats`** *(requires `MerchelloAuthorizationPolicies.OrdersReadOrReportsRead`)* → `DashboardStatsDto`: `StoreCurrencyCode`, `StoreCurrencySymbol`, `OrdersThisMonth`, `OrdersChangePercent`, `RevenueThisMonth`, `RevenueChangePercent`, `ProductCount`, `ProductCountChange`, `CustomerCount`, `CustomerCountChange`.
- **`POST /umbraco/api/v1/orders/export`** *(requires composite `MerchelloAuthorizationPolicies.OrdersExport`: **both** `Merchello.Orders.Read` **AND** `Merchello.Customers.Export`)* → accepts `{ "fromDate": "...", "toDate": "..." }` (`ExportOrderDto`) and returns `List<OrderExportItemDto>` with invoice-level CSV fields. `SubTotal - Discount + Shipping + PaymentFee` is the `Total`; add `Tax` when `PricesIncludeTax` is `false`. For a tax-exempt buyer in a shop with tax-inclusive prices, `SubTotal` and `Discount` are without tax, as charged. `Shipping` and `PaymentFee` include their tax when `PricesIncludeTax` is `true` and are without tax otherwise, whichever way the shipping prices were entered. One export holds at most 50,000 orders: a larger range returns `400` with a message to choose a shorter one.

## API Summary

| Method | Endpoint | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/umbraco/api/v1/reporting/summary` | `ReportsRead` | KPI summary, deltas, and daily/hourly sparklines |
| `GET` | `/umbraco/api/v1/reporting/breakdown` | `ReportsRead` | Sales, COGS, gross profit & margin breakdown (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/sales-timeseries` | `ReportsRead` | Legacy daily sales points (`400` if range > 730 days) |
| `GET` | `/umbraco/api/v1/reporting/sales-timeseries-with-totals` | `ReportsRead` | Multi-granularity sales series with server totals & comparison |
| `GET` | `/umbraco/api/v1/reporting/aov-timeseries` | `ReportsRead` | Legacy daily AOV points (`400` if range > 730 days) |
| `GET` | `/umbraco/api/v1/reporting/aov-timeseries-with-totals` | `ReportsRead` | Multi-granularity AOV series with server totals & comparison |
| `GET` | `/umbraco/api/v1/reporting/best-sellers` | `ReportsRead` | Best-selling products with COGS, profit & margin (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/tax-liability` | `ReportsRead` | Tax liability by country, region, tax group, rate & VAT reverse charge (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/product-performance` | `ReportsRead` | Product performance & RMA return rate by SKU/Product/Collection/Vendor (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/sales-by-dimension` | `ReportsRead` | 12-dimension sales breakdown (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/payment-reconciliation` | `ReportsRead` | Payments, refunds, chargebacks, disputes & settlement FX variance (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/inventory-valuation` | `ReportsRead` | Warehouse inventory valuation, sell-through, low/out/dead stock (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/customer-cohorts` | `ReportsRead` | First-time vs returning, LTV percentiles & monthly cohort retention matrix (`?format=csv\|xlsx`) |
| `GET` | `/umbraco/api/v1/reporting/export/{reportType}` | `ReportsRead` | Unified streaming CSV/XLSX download for any report |
| `GET` | `/umbraco/api/v1/orders/stats` | `OrdersReadOrReportsRead` | Today's order counts and unpaid/overdue totals |
| `GET` | `/umbraco/api/v1/orders/dashboard-stats` | `OrdersReadOrReportsRead` | Monthly dashboard stats with percent change |
| `POST` | `/umbraco/api/v1/orders/export` | `OrdersExport` | Invoice-level rows for CSV export (`Orders.Read` **AND** `Customers.Export`) |

## Related Topics

- [Orders Overview](../orders/orders-overview.md)
- [Returns & Exchanges (RMA)](../orders/returns-and-rma.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Admin API](../api/admin-api.md)
