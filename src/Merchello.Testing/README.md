# Umbraco.Community.Merchello.Testing

Fluent test builders and an isolated SQLite `InMemoryMerchelloTestHost` for unit-testing custom Merchello checkout rules, composable discount rule providers, price adjusters, tax calculators, and store configuration sync pipelines — without booting Umbraco CMS.

Supports **Merchello `2.x`** (Umbraco 17 LTS, `[17.4.0, 18.0.0)`, `.NET 10`), **`3.x`** (Umbraco 18, `[18.0.0, 19.0.0)`, `.NET 10`), and **`4.x`** (Umbraco 19, `[19.0.0, 20.0.0)`, `.NET 11`).

## Install

```bash
# Umbraco 17 LTS (2.x) — use 3.* for Umbraco 18, or 4.* for Umbraco 19 (.NET 11)
dotnet add package Umbraco.Community.Merchello.Testing --version 2.*
```

## Quick Start

```csharp
using Merchello.Testing.Builders;
using Merchello.Testing.Host;

using var host = new InMemoryMerchelloTestHost(storeCurrencyCode: "GBP", defaultShippingCountry: "GB");

var store = new StoreBuilder()
    .WithStoreKey("uk")
    .WithDisplayName("UK Store")
    .WithCurrency("GBP")
    .WithDefaultCountry("GB")
    .WithPricesIncludeTax(true, homeTaxCountryCode: "GB")
    .Build();

var product = new ProductBuilder()
    .WithName("Heritage Wool Coat")
    .WithSku("COAT-001")
    .WithPrice(120.00m)
    .Build();

var basket = new BasketBuilder()
    .WithCurrency("GBP", "£")
    .WithPricesIncludeTax(true)
    .AddProduct(product, quantity: 2, taxRate: 20m)
    .Build();

await host.SeedAsync(db =>
{
    db.MerchelloStores.Add(store);
    return Task.CompletedTask;
});
```

## Included Builders & Host

- `StoreBuilder` — single-store or multi-store `MerchelloStore` records (gross/net tax, price freezing, rounding, invoice templates).
- `CustomerBuilder` — retail, B2B `TaxExempt`, or Net-30 account-terms `Customer` records.
- `ProductBuilder` — standard, digital, subscription, scheduled, or bundle `ProductRoot` + `Product` records.
- `BasketBuilder` — baskets with products, custom lines, discounts, shipping, and currency/tax flags.
- `InvoiceBuilder` — invoices with orders, line items, locked FX rates (`*InStoreCurrency`), and payments.
- `InMemoryMerchelloTestHost` — isolated SQLite `MerchelloDbContext` + `IEFCoreScopeProvider<MerchelloDbContext>`, `ICurrencyService`, `ITaxCalculationService`, `LineItemFactory`, `IStoreConfigSyncService`, and configurable `IExchangeRateCache` mock.

Documentation: [Automated Testing Guide](https://YodasMyDad.github.io/Merchello/extending/automated-testing/).
