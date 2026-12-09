---
title: Automated Testing with Merchello.Testing
description: Unit and integration test custom Merchello checkout rules, discount providers, tax math, price adjusters, and handlers using fluent builders and InMemoryMerchelloTestHost.
---

# Automated Testing with `Umbraco.Community.Merchello.Testing`

Testing custom discount rules, B2B tax-exempt VAT math, multi-currency rounding, or store config sync shouldn't require booting the entire Umbraco CMS host or hand-crafting dozens of EF Core entity properties in every test.

The **`Umbraco.Community.Merchello.Testing`** NuGet package ships clean **fluent entity builders** and an isolated, disposable SQLite **`InMemoryMerchelloTestHost`** (matching `Umbraco.Commerce.Testing`) so agency teams can write fast, deterministic xUnit/NUnit/MSTest suites in milliseconds.

## What's Inside the Package

```mermaid
flowchart LR
    Test["Your xUnit / NUnit Test"] --> Builders["Fluent Builders\nStoreBuilder, CustomerBuilder,\nProductBuilder, BasketBuilder, InvoiceBuilder"]
    Test --> Host["InMemoryMerchelloTestHost\nIsolated Temp SQLite MerchelloDbContext\nGeneric IEFCoreScopeProvider Proxy\nCurrencyService, TaxCalculationService,\nLineItemFactory, StoreConfigSyncService,\nExchangeRateCacheMock"]
    Builders --> Host
```

## Installation

```bash
dotnet add package Umbraco.Community.Merchello.Testing
```

## Quick Start (xUnit + Shouldly)

```csharp
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Services.Models;
using Merchello.Testing.Builders;
using Merchello.Testing.Host;
using Shouldly;
using Xunit;

public class CustomCommerceRulesTests
{
    [Fact]
    public async Task GrossPricing_B2BTaxExemptCustomer_StripsEmbeddedHomeVat()
    {
        using var host = new InMemoryMerchelloTestHost(
            storeCurrencyCode: "GBP",
            defaultShippingCountry: "GB");

        host.SetExchangeRate("EUR", "GBP", 0.85m);

        var store = new StoreBuilder()
            .WithStoreKey("uk")
            .WithDisplayName("UK Flagship")
            .WithCurrency("GBP")
            .WithDefaultCountry("GB")
            .WithPricesIncludeTax(true, homeTaxCountryCode: "GB")
            .Build();

        var b2bCustomer = new CustomerBuilder()
            .WithEmail("buyer@acme-wholesale.co.uk")
            .WithTaxExempt(true, "GB123456789")
            .WithAccountTerms(30, creditLimit: 10000m)
            .Build();

        var subscriptionProduct = new ProductBuilder()
            .WithName("Monthly Espresso Plan")
            .WithSku("ESPRESSO-MO")
            .WithPrice(20.00m)
            .AsSubscription(BillingInterval.Monthly, intervalCount: 1, trialDays: 14)
            .Build();

        await host.SeedAsync(db =>
        {
            db.MerchelloStores.Add(store);
            db.Customers.Add(b2bCustomer);
            return Task.CompletedTask;
        });

        var taxResult = host.TaxCalculationService.CalculateOrderTax(new OrderTaxInput
        {
            PricesIncludeTax = true,
            IsTaxExempt = true,
            HomeTaxRate = 20m,
            TaxableItems =
            [
                new TaxableItemWithDiscounts
                {
                    ItemTotal = 20.00m,
                    TaxRate = 20m,
                    IsTaxable = true
                }
            ]
        }, "GBP");

        taxResult.TotalTax.ShouldBe(0m);
        taxResult.GrossSubtotalAdjustment.ShouldBe(-3.33m);
    }
}
```

## Builder Reference

- **`StoreBuilder`:** `WithStoreKey`, `WithDisplayName`, `WithCurrency`, `WithDefaultCountry`, `WithPricesIncludeTax`, `WithFreezeBasketPrices`, `WithOrderRoundingMode`, `WithTaxCalculationSource`, `WithMeasurementSystem`, `WithInvoicePrefix`, `AsDefault`.
- **`CustomerBuilder`:** `WithEmail`, `WithName`, `WithPhone`, `WithMemberKey`, `WithTaxExempt`, `WithAccountTerms`, `WithPreferredCulture`, `WithExtendedData`.
- **`ProductBuilder`:** `WithName`, `WithRootUrl`, `WithSku`, `WithPrice`, `WithCostOfGoods`, `WithStatus`, `WithSchedule`, `AsDigital`, `AsSubscription`, `AsBundle`, `AddBundleComponent`, `BuildRoot()`, `Build()`.
- **`BasketBuilder`:** `WithStoreId`, `WithCustomerId`, `WithCurrency`, `WithPricesIncludeTax`, `WithCulture`, `WithBillingAddress`, `WithShippingAddress`, `AddProduct`, `AddCustomLineItem`, `AddDiscount`, `WithShipping`.
- **`InvoiceBuilder`:** `WithStoreId`, `WithInvoiceNumber`, `WithCustomer`, `WithCurrency`, `WithStoreCurrency`, `WithExchangeRate`, `WithPricesIncludeTax`, `AddLineItem`, `WithPayment`.
- **`InMemoryMerchelloTestHost`:** `CreateDbContext()`, `ScopeProvider` (dynamic generic `IEFCoreScopeProvider<MerchelloDbContext>` supporting any return type), `SeedAsync(...)`, `SetExchangeRate(...)`, `Reset()`, `Dispose()`.

## Related Guides

- [Config Sync, uSync &amp; Deploy](config-sync-and-devops.md)
- [Discount Rules &amp; External Product Adapters](discount-rules-and-adapters.md)
- [Extension Manager](extension-manager.md)
