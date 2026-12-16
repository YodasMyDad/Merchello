---
description: Merchello reporting and analytics API reference covering store-currency KPIs, sales/COGS breakdowns, time-series validation, best sellers, and order CSV exports.
---

# Reporting and Analytics

All reporting queries run through [`IReportingService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/Interfaces/IReportingService.cs) ([implementation](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/ReportingService.cs)) and aggregate monetary values in **store currency** (`*InStoreCurrency` fields on invoices, orders, payments, and line items). Backoffice endpoints live under `/umbraco/api/v1` on [`ReportingApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ReportingApiController.cs) and [`OrdersApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/OrdersApiController.cs).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/analytics</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Analytics Dashboard](../assets/screenshots/backoffice-analytics.png){ loading=lazy }

<figcaption><strong>Analytics Workspace:</strong> Gross sales, returning customer rate, orders fulfilled, daily sparklines, period-over-period revenue curves, AOV trends, and COGS/margin breakdowns. All normalized to store currency.</figcaption>
</figure>

## Period Comparison (`compareMode`)

Summary, breakdown, and `-with-totals` time series endpoints accept `startDate`, `endDate`, `compareMode` ([`CompareMode.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reporting/Services/Parameters/CompareMode.cs)), and optional `comparisonStartDate`/`comparisonEndDate`:

| `compareMode` | Behavior |
| --- | --- |
| `Previous` *(default)* | Preceding period of equal length |
| `PreviousYear` | Same calendar dates one year earlier |
| `Custom` | Explicit `comparisonStartDate` and `comparisonEndDate` (falls back to `Previous` if omitted) |
| `None` | Disables comparison (deltas return `0` or `null`) |

!!! warning "Date Range Validation (`400 Bad Request`)"
    Every `/umbraco/api/v1/reporting/*` endpoint validates date ranges strictly and returns **`400 Bad Request`** (`{ "error": "..." }`) rather than silently clamping when `endDate < startDate`, `(endDate - startDate) > 730 days`, a custom comparison range is reversed or exceeds 730 days, or `startDate` is too early for the requested `compareMode`.

## KPI Summary

```http
GET /umbraco/api/v1/reporting/summary?startDate=2025-01-01&endDate=2025-01-31&compareMode=Previous
```

Returns `AnalyticsSummaryDto` containing:

- `GrossSales`, `ReturningCustomerRate` (% of customers in period who ordered before `startDate`), `OrdersFulfilled`, `TotalOrders`
- Percentage deltas: `GrossSalesChange`, `ReturningCustomerRateChange`, `OrdersFulfilledChange`, `TotalOrdersChange`
- Daily sparkline arrays: `GrossSalesSparkline`, `ReturningCustomerSparkline`, `OrdersFulfilledSparkline`, `TotalOrdersSparkline`

## Sales Breakdown

```http
GET /umbraco/api/v1/reporting/breakdown?startDate=2025-01-01&endDate=2025-01-31&compareMode=Previous
```

Returns `SalesBreakdownDto` (each metric also has a `*Change` comparison field):

| Field | Calculation |
| --- | --- |
| `GrossSales` | Sum of invoice subtotals (store currency) |
| `Discounts` | Sum of invoice discounts |
| `Returns` | Absolute sum of successful refund, partial-refund, and lost-chargeback (`PaymentType.Chargeback`) payments attributed by `Payment.DateCreated` (so closed prior periods never shift retroactively) |
| `NetSales` | `GrossSales - Discounts - Returns` |
| `ShippingCharges` | Sum of order shipping costs |
| `ReturnFees` | Return fees (currently `0`) |
| `Taxes` | Sum of invoice taxes |
| `TotalSales` | `NetSales + ShippingCharges + Taxes - ReturnFees` |
| `TotalCost` | COGS across `Product`, `Addon`, and `Custom` line items (`Cost * Quantity`) |
| `GrossProfit` | `NetSales - TotalCost` |
| `GrossProfitMargin` | `(GrossProfit / NetSales) * 100` (`GrossProfitMarginChange` is percentage-point delta) |

## Time Series Data

Prefer the `-with-totals` endpoints. They return `TimeSeriesResultDto` (`DataPoints`, `PeriodTotal`, `ComparisonTotal`, `PercentChange`) calculated server-side so clients do not duplicate aggregation math:

```http
GET /umbraco/api/v1/reporting/sales-timeseries-with-totals?startDate=2025-01-01&endDate=2025-01-31
GET /umbraco/api/v1/reporting/aov-timeseries-with-totals?startDate=2025-01-01&endDate=2025-01-31
```

Raw point-only endpoints (`/sales-timeseries` and `/aov-timeseries`) return `List<TimeSeriesDataPointDto>` (`Date`, `Value`, `ComparisonValue`) and enforce the same **730-day maximum** (`400 Bad Request` if exceeded).

## Best Sellers (Service Only)

`IReportingService.GetBestSellersAsync()` ranks products by total quantity sold across confirmed orders (`Processing` through `Completed`, excluding `Cancelled` and `OnHold`). It is not exposed as a dedicated REST endpoint:

```csharp
var bestSellers = await reportingService.GetBestSellersAsync(
    take: 8,
    fromDate: DateTime.UtcNow.AddDays(-30),
    toDate: DateTime.UtcNow,
    cancellationToken: ct);
```

## Order Stats, Dashboard Stats & CSV Export

Exposed on [`OrdersApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/OrdersApiController.cs):

- **`GET /umbraco/api/v1/orders/stats`** → `OrderStatsDto`: `OrdersToday`, `ItemsOrderedToday`, `OrdersFulfilledToday`, `TotalOutstandingValue`, `OutstandingInvoiceCount`, `OverdueInvoiceCount`, `CurrencyCode`.
- **`GET /umbraco/api/v1/orders/dashboard-stats`** → `DashboardStatsDto`: `StoreCurrencyCode`, `StoreCurrencySymbol`, `OrdersThisMonth`, `OrdersChangePercent`, `RevenueThisMonth`, `RevenueChangePercent`, `ProductCount`, `ProductCountChange`, `CustomerCount`, `CustomerCountChange`.
- **`POST /umbraco/api/v1/orders/export`** → accepts `{ "fromDate": "...", "toDate": "..." }` (`ExportOrderDto`) and returns `List<OrderExportItemDto>` with invoice-level CSV fields: `InvoiceNumber`, `InvoiceDate`, `PaymentStatus`, `BillingName`, `SubTotal`, `Tax`, `Shipping`, `Total`, `CurrencyCode`, `StoreCurrencyCode`, and `*InStoreCurrency` equivalents.

## API Summary

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/reporting/summary` | KPI summary, deltas, and sparklines |
| `GET` | `/umbraco/api/v1/reporting/breakdown` | Sales, COGS, and profit breakdown |
| `GET` | `/umbraco/api/v1/reporting/sales-timeseries` | Daily sales points (`400` if range > 730 days) |
| `GET` | `/umbraco/api/v1/reporting/sales-timeseries-with-totals` | Daily sales with server totals & comparison (`400` if range > 730 days) |
| `GET` | `/umbraco/api/v1/reporting/aov-timeseries` | Daily AOV points (`400` if range > 730 days) |
| `GET` | `/umbraco/api/v1/reporting/aov-timeseries-with-totals` | Daily AOV with server totals & comparison (`400` if range > 730 days) |
| `GET` | `/umbraco/api/v1/orders/stats` | Today's order counts and unpaid/overdue totals |
| `GET` | `/umbraco/api/v1/orders/dashboard-stats` | Monthly dashboard stats with percent change |
| `POST` | `/umbraco/api/v1/orders/export` | Invoice-level rows for CSV export |

## Related Topics

- [Orders Overview](../orders/orders-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Admin API](../api/admin-api.md)
