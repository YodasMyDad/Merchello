# Umbraco.Community.Merchello.Core

Core commerce domain library for **Merchello** on Umbraco 17 LTS (`v2.x`) and Umbraco 18 (`v3.x`).

## What's Included

- **Domain Models & Services** for products, variants, add-ons, digital downloads, multi-warehouse inventory, baskets, checkout orchestration, orders, invoices, discounts, upsells, customers, segments, multi-currency, email, webhooks, reporting, product feeds, and UCP.
- **Provider Abstractions & Built-in Providers** (`IPaymentProvider`, `IShippingProvider`, `ITaxProvider`, `IFulfilmentProvider`, `IExchangeRateProvider`, `IAddressLookupProvider`, `IOrderGroupingStrategy`, `ICommerceProtocolAdapter`, and more) — reference this package from class libraries when building custom Merchello providers or notification handlers.
- **EF Core DbContext & Domain Factories** shared across SQLite (`Umbraco.Community.Merchello.Core.Sqlite`) and SQL Server (`Umbraco.Community.Merchello.Core.SqlServer`).

## Version Compatibility

| `Umbraco.Community.Merchello.Core` | Umbraco CMS | .NET |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | .NET 10 |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | .NET 10 |

## Installation

For an Umbraco web application, install the umbrella package **`Umbraco.Community.Merchello`** (which includes `Core`, EF migrations, checkout views, APIs, and the backoffice UI). Reference `Umbraco.Community.Merchello.Core` directly when authoring custom provider/extension class libraries:

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet add package Umbraco.Community.Merchello.Core --version 2.0.0

# Umbraco 18 (Merchello v3)
dotnet add package Umbraco.Community.Merchello.Core --version 3.0.0
```

Full developer documentation: [https://YodasMyDad.github.io/Merchello/](https://YodasMyDad.github.io/Merchello/).
