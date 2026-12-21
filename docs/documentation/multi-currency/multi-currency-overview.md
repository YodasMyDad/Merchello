---
description: Multi-currency storefront display, checkout exchange-rate locking, store-currency reporting, and currency rounding rules in Merchello.
---

# Multi-Currency Support

Merchello sells in multiple presentment currencies while keeping a single **store currency** (`StoreCurrencyCode`, default `"USD"`, configured in Backoffice **Merchello → Configuration → Store Settings → General & Policies → Store & Currency** via `IMerchelloStoreSettingsService` and locked once your first invoice is created) as the financial source of truth.

> **Critical invariants:**
>
> - Basket amounts stay in **store currency** and **never** mutate when display currency changes; display amounts are calculated on the fly.
> - **Display** uses a **store → presentment** rate (`StorefrontDisplayContext.ExchangeRate`) with **multiply**: `storeAmount * displayRate`.
> - **Checkout / invoice creation** uses a **presentment → store** rate (`Invoice.PricingExchangeRate`) with **divide**: `storeAmount / pricingRate`.
> - At invoice creation, lock `PricingExchangeRate`, `PricingExchangeRateSource`, and `PricingExchangeRateTimestampUtc`, and persist `*InStoreCurrency` reporting equivalents.
> - **Never** charge a customer from display amounts. Always use the invoice conversion path.

## Store Currency vs Presentment Currency

Product prices in the database and all monetary totals on `Basket` are stored in **store currency**. Changing the customer's display currency updates only the `Merchello.Currency` cookie and `Basket.Currency`/`CurrencySymbol` preference; stored basket amounts never drift.

Once a basket is converted to an `Invoice` at checkout, primary monetary fields on the `Invoice`, its `Order`s, and `LineItem`s are persisted in the customer's **presentment currency**, alongside `*InStoreCurrency` equivalents for reporting.

## Exchange Rate Direction

Display and invoice creation query `IExchangeRateCache` in **opposite directions**, which is why display multiplies and invoice creation divides:

| Context | Rate Queried | Formula | Example (`USD` store, `GBP` customer, `1 GBP = 1.25 USD`) |
|---------|--------------|---------|---------------------------------------------------------|
| UI display (product / basket) | `GetRateAsync(store, presentment)` = `0.80` (`USD → GBP`) | `storeAmount * displayRate` | `$100.00 * 0.80 = £80.00` (with 20% VAT: `$100 * 1.20 * 0.80 = £96.00`) |
| Invoice creation (checkout) | `GetRateQuoteAsync(presentment, store)` = `1.25` (`GBP → USD`) | `Round(storeAmount / pricingRate)` | `$120.00 / 1.25 = £96.00` |
| Reporting (`*InStoreCurrency`) | Locked `Invoice.PricingExchangeRate` = `1.25` | `Round(presentmentAmount * pricingRate)` | `£96.00 * 1.25 = $120.00` |

See [architecture.md (Section 4)](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/architecture.md#4-multi-currency-price-lists--store-isolation) for the complete worked example and tax-inclusive math.

## Rate Locking at Invoice Creation

When an invoice is created in a currency different from `StoreCurrencyCode`, `InvoiceService` queries `IExchangeRateCache.GetRateQuoteAsync(presentmentCurrency, storeCurrency, ct)` (returning an [`ExchangeRateQuote`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Models/ExchangeRateQuote.cs)) and locks six currency/audit fields on [`Invoice.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/Invoice.cs):

| Field | Description | Example |
|-------|-------------|---------|
| `CurrencyCode` | Customer's presentment currency (ISO 4217) | `"GBP"` |
| `CurrencySymbol` | Snapshot currency symbol | `"£"` |
| `StoreCurrencyCode` | Store currency snapshot (protects reporting if settings change) | `"USD"` |
| `PricingExchangeRate` | Locked presentment-to-store rate (`null` if same as store currency) | `1.25` |
| `PricingExchangeRateSource` | Provider alias that supplied the rate | `"frankfurter"` |
| `PricingExchangeRateTimestampUtc` | UTC timestamp when the rate was captured | `2026-03-15T14:30:00Z` |

All subsequent invoice edits, payments, and refunds use this locked rate so the customer pays the exact checkout amount regardless of later FX fluctuations.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/orders</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Multi-Currency Orders List](../assets/screenshots/backoffice-orders-list.png){ loading=lazy }

<figcaption><strong>Multi-Currency Order Ledger:</strong> Presentment totals (<code>CAD</code>, <code>GBP</code>, <code>EUR</code>, <code>USD</code>) displayed alongside locked store-currency equivalents.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/orders/inv-0116</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Locked Exchange Rate Audit on Order Detail](../assets/screenshots/backoffice-order-detail.png){ loading=lazy }

<figcaption><strong>Locked Rate Provenance:</strong> Every multi-currency order records the exact locked rate, provider source (e.g. <code>frankfurter</code>), and UTC timestamp.</figcaption>
</figure>
</div>

## Store Currency Equivalents

Reporting queries sum the `*InStoreCurrency` fields across `Invoice`, `Order`, and `LineItem` without historical FX lookups (see [architecture.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/architecture.md#4-multi-currency-price-lists--store-isolation)):

| Entity | Presentment Field | Store Currency Reporting Field |
|--------|-------------------|--------------------------------|
| `Invoice` | `SubTotal`, `Discount`, `Tax`, `Total`, `PaymentFee` | `SubTotalInStoreCurrency`, `DiscountInStoreCurrency`, `TaxInStoreCurrency`, `TotalInStoreCurrency`, `PaymentFeeInStoreCurrency` |
| `Order` | `ShippingCost`, `DeliveryDateSurcharge` | `ShippingCostInStoreCurrency`, `DeliveryDateSurchargeInStoreCurrency` |
| `LineItem` | `Amount`, `Cost`, `OriginalAmount` | `AmountInStoreCurrency`, `CostInStoreCurrency`, `OriginalAmountInStoreCurrency` |

## Display vs Checkout Conversion

- **Display path:** Use `IStorefrontContextService.GetDisplayContextAsync()` and `DisplayCurrencyExtensions` (`basket.GetDisplayAmounts(...)`, `lineItem.GetDisplayLineItemTotal(...)`, `lineItem.GetDisplayLineItemUnitPrice(...)`).
- **Checkout / payment path:** Use `ICurrencyService.ConvertToPresentmentCurrency(storeAmount, pricingQuote.Rate, presentmentCurrency)` (which divides by `pricingQuote.Rate` and rounds per currency) and charge from the locked invoice amounts using `ICurrencyService.ToMinorUnits(...)`.

```csharp
// WRONG - charging from display amounts
var displayAmounts = basket.GetDisplayAmounts(displayContext, currencyService);
paymentAmount = displayAmounts.Total;

// CORRECT - invoice conversion path (presentment -> store rate, divide)
var quote = await exchangeRateCache.GetRateQuoteAsync(presentmentCurrency, storeCurrency, ct);
var total = currencyService.ConvertToPresentmentCurrency(basket.Total, quote!.Rate, presentmentCurrency);
```

## Country → Currency Auto-Selection

Changing a shipping country maps the customer's display currency via `ICountryCurrencyMappingService.GetCurrencyForCountry(countryCode)` (63 built-in country-to-currency mappings, fallback `"USD"`) and persists it in the `Merchello.Currency` cookie (30-day expiry).

Customers can inspect or override their display currency via [`StorefrontApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontApiController.cs):

```http
GET  /api/merchello/storefront/currency
POST /api/merchello/storefront/currency   { "currencyCode": "EUR" }
```

## Rounding and Formatting Rules

- Use `ICurrencyService.Round()` / `FormatAmount()` / `ToMinorUnits()` on the server; decimal places vary by currency (0 for JPY/KRW/CLP, 3 for BHD/KWD/OMR, 2 by default).
- Never use JavaScript `.toFixed()`. Use server-formatted strings from `ICurrencyService.FormatAmount()` (or browser `Intl.NumberFormat`) in storefronts, and `formatCurrency` / `formatNumber` from `@shared/utils/formatting.js` in backoffice TypeScript.

## Next Steps

- [Exchange Rate Providers](exchange-rate-providers.md): fetching, caching, and refreshing rates
- [Creating Custom Exchange Rate Providers](../extending/creating-exchange-rate-providers.md): implementing `IExchangeRateProvider`
- [Checkout Flow](../checkout/checkout-flow.md): where rate locking runs in checkout
- [Payments Overview](../payments/payment-system-overview.md): how payment providers consume locked invoice amounts
