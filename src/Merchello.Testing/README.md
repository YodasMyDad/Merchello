# Umbraco.Community.Merchello.Testing

Fluent test builders and an isolated SQLite `InMemoryMerchelloTestHost` for unit-testing custom Merchello checkout rules, composable discount rule providers, price adjusters, tax calculators, and store configuration sync pipelines — without booting Umbraco CMS.

## Install

```bash
dotnet add package Umbraco.Community.Merchello.Testing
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

- `StoreBuilder` — build single-store or multi-store `MerchelloStore` records (gross/net tax, price freezing, rounding, invoice templates).
- `CustomerBuilder` — build retail, B2B `TaxExempt`, or Net-30 account-terms `Customer` records.
- `ProductBuilder` — build standard, digital, subscription, scheduled, or bundle `ProductRoot` + `Product` records.
- `BasketBuilder` — build baskets with products, custom lines, discounts, shipping, and currency/tax flags.
- `InvoiceBuilder` — build invoices with orders, line items, locked FX rates (`*InStoreCurrency`), and payments.
- `InMemoryMerchelloTestHost` — isolated SQLite `MerchelloDbContext` + generic `IEFCoreScopeProvider<MerchelloDbContext>`, `ICurrencyService`, `ITaxCalculationService`, `LineItemFactory`, `IStoreConfigSyncService`, and configurable `IExchangeRateCache` mock.
