# Umbraco.Community.Merchello.Core

Core commerce domain library for **Merchello** on Umbraco 17 LTS (`2.x`), Umbraco 18 (`3.x`), and Umbraco 19 (`4.x`).

## What's Included

- **Commerce Domain & Services:** Multi-Store & Multi-Language commerce (28 languages + RTL), Markets & Fixed Per-Currency Price Lists, Tax-Inclusive (Gross) & Net VAT math, Products/Variants/Add-Ons/Bundles/Digital Downloads, Automated Smart Collections, Backorders & Back-in-Stock Waitlist, Scheduled Price Sales, Pluggable Product Reviews & Ratings, Multi-Gateway Subscriptions & Selling Plans, Gift Cards & Store Credit, Draft Orders & B2B Quotes, Returns & Exchanges (RMA), Click & Collect (Local Pickup), Custom Order Sub-Statuses & Branded PDF/Export Documents, Composable Discounts & Price Adjusters, Upsells, Abandoned Checkout Recovery, Pluggable Search, Product SEO Redirects & XML Sitemap, Customer Lifecycle & GDPR (Merge, DSAR, Erasure, Account Activation), Granular 20-Verb RBAC & Refund Caps, Scoped M2M Admin API Keys, Compliance Audit Trail, Unified 6-Entity DataSync, Zero-PII Config Sync, Product Feeds (Google, OpenAI, Meta, TikTok, Pinterest), MJML Emails, Webhooks with Circuit Breaker, Financial/Tax Reporting, UCP, and built-in MCP server infrastructure.
- **18 Auto-Discovered Plugin Abstractions (`ExtensionManager`):** `IPaymentProvider`, `IShippingProvider`, `ITaxProvider`, `IFulfilmentProvider`, `IExchangeRateProvider`, `IAddressLookupProvider`, `IOrderGroupingStrategy`, `IEmailAttachment`, `IProductFeedValueResolver`, `IHealthCheck`, `IMerchelloAction`, `ICommerceProtocolAdapter`, `IImportSourceAdapter`, `IDiscountRuleProvider`, `IPriceAdjuster`, `IAmountAdjuster`, `ISearchProvider`, and `IReviewProvider` — plus all built-in providers.
- **Shared EF Core DbContext & Domain Factories** used by `Umbraco.Community.Merchello.Core.Sqlite` and `Umbraco.Community.Merchello.Core.SqlServer`.

## Version Compatibility

| `Umbraco.Community.Merchello.Core` | Umbraco CMS | .NET |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | .NET 10 |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | .NET 10 |
| **`4.x`** | `[19.0.0, 20.0.0)` (Umbraco 19) | .NET 11 |

## Installation

For an Umbraco website, install **`Umbraco.Community.Merchello`** (includes `Core`, EF migrations, Backoffice UI, Checkout, Drop-In Widgets, and APIs). Reference `Umbraco.Community.Merchello.Core` directly when authoring custom provider or extension class libraries:

```bash
# Umbraco 17 LTS (.NET 10, Merchello 2.x)
dotnet add package Umbraco.Community.Merchello.Core --version 2.*

# Umbraco 18 (.NET 10, Merchello 3.x)
dotnet add package Umbraco.Community.Merchello.Core --version 3.*

# Umbraco 19 (.NET 11, Merchello 4.x)
dotnet add package Umbraco.Community.Merchello.Core --version 4.*
```

Full developer documentation: [https://YodasMyDad.github.io/Merchello/](https://YodasMyDad.github.io/Merchello/).
