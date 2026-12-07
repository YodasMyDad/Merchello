# Merchello

[![NuGet](https://img.shields.io/nuget/vpre/Umbraco.Community.Merchello?color=0273B3)](https://www.nuget.org/packages/Umbraco.Community.Merchello)
[![Downloads](https://img.shields.io/nuget/dt/Umbraco.Community.Merchello?color=cc9900)](https://www.nuget.org/packages/Umbraco.Community.Merchello/)

**Enterprise ecommerce for Umbraco v17 LTS & v18 (`net10.0`).** A full-featured online store with an optional integrated Shopify-style checkout, backoffice management UI, native Umbraco.AI integration, and a pluggable provider architecture.

## Full Documentation & Upgrade Guide

- **Documentation:** [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/) for installation, starter-site walkthrough, configuration reference, checkout flow, extending Merchello with custom providers, and storefront/admin/webhook API references.
- **Upgrading from v1.x?** Read the [Upgrading Guide (v1.x → v2 / v3)](https://YodasMyDad.github.io/Merchello/getting-started/upgrading/) before updating packages.

## Umbraco Version Compatibility

Each Merchello major version targets one Umbraco CMS major release line:

| Merchello Version | Branch | Umbraco CMS | `Umbraco.AI.Core` (optional) |
| --- | --- | --- | --- |
| **`2.x`** | `v17/main` *(tracked by `main`)* | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` |
| **`3.x`** | `v18/main` | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` |
| **`4.x`** *(planned)* | `v19/main` | Umbraco 19 | Matching `19.x` |

All packages (`Umbraco.Community.Merchello`, `.Core`, `.Core.Sqlite`, `.Core.SqlServer`, `.AI`, and `.StarterSite`) ship in lockstep per release line.

## Example Starter Site

The `Merchello.Site` project in this repo is a working example store (It's what is used for the .NET Template below) that allows you to see how to render products, collections/categories, add to cart etc...

Just create a fork of this project, and run the app (Make sure you have cleared any database connection strings) and install Umbraco, you can then install the content using usync, **just watch the video below** - Same applies to the .NET template

[![Starter Site YouTube Video](https://img.youtube.com/vi/jRSXaJpZekE/0.jpg)](https://www.youtube.com/watch?v=jRSXaJpZekE)

## .NET Template (Starter Site)

The fastest way to a complete, working store. Our .NET template scaffolds a brand-new Umbraco project with Merchello pre-installed **and** a full example storefront - product pages, categories, add-to-cart, checkout, order confirmations - the lot. It's a real end-to-end site you can run straight away, then restyle and rebuild around your brand.

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet new install Umbraco.Community.Merchello.StarterSite::2.0.0
dotnet new merchello-starter -n MyStore

# Umbraco 18 (Merchello v3)
dotnet new install Umbraco.Community.Merchello.StarterSite::3.0.0
dotnet new merchello-starter -n MyStore
```

This will scaffold a project named MyStore.Web (it appends .Web automatically). You can override the project name with --projectName:

```bash
dotnet new merchello-starter -n MyStore --projectName MyCustomProjectName
```

For local development, enable optional sample seed data in `appsettings.json` (store name, base currency, shipping country, tax display, and branding are configured in the first-run **Setup Wizard** and **Merchello → Settings**):

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

### uSync

Don't forget to watch the video about using uSync to get the starter content and doc types setup and running.

## Nuget (Existing site or from scratch)

Or if you want to use the Nuget package directly and build out your own front end, just install the latest version of Umbraco and then install the Merchello nuget package. **Remember, you are only installing Merchello and not the Starter Site (Front end)**.

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet add package Umbraco.Community.Merchello --version 2.0.0

# Umbraco 18 (Merchello v3)
dotnet add package Umbraco.Community.Merchello --version 3.0.0

# Optional: Native Umbraco.AI integration (entity adapters, Copilot tools, knowledge set)
dotnet add package Umbraco.Community.Merchello.AI --version 2.0.0 # or 3.0.0 for Umbraco 18
```

Then you need to add merchello to the Umbraco builder

```csharp
builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
      .AddMerchello()  <<====
    .Build();
```

Add a minimal `"Merchello"` infrastructure section to `appsettings.json` (set `InstallSeedData` to `false` if you don't want sample seed data):

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

Store currency, default shipping country, display settings, and policies are configured once in the Backoffice **Setup Wizard** and managed under **Merchello → Settings**.

Once installed, the built-in **Administrators** group is granted access to the **Merchello** section automatically on first run. For any other user groups (Editors, Store Managers, or API users), enable the **Merchello** section under **Settings → User Groups**.

### Seed Data

If you left InstallSeedData = true and now click on the main Merchello root branch in the tree, you should see an Install Seed data panel. If you click install, that will install a lot of test data, it can take some time, the panel will disappear when it's done.

## What's Included

### Checkout & Storefront

- **Integrated checkout:** self-hosted Light-DOM Lit + TypeScript single-page checkout (zero CDN) covering addresses, shipping, discounts, payment, guest/registered customers, express checkout, and Razor slot customization
- **Headless & SPA ready:** opt out of Razor views (`EnableCheckout: false`, `EnableProductRendering: false`), consume the complete `merchello-storefront` OpenAPI spec across all 9 public JSON controllers, configure cross-origin cookies/sessions via `Merchello:Cookies`, and serialize Merchello pickers cleanly through Umbraco's Content Delivery API (`IDeliveryApiPropertyValueConverter`)
- **Post-purchase upsells:** rules engine with one-click add-to-order via saved payment method
- **Abandoned cart recovery:** automatic detection, email sequences, basket restoration
- **Product routing:** products render at root-level URLs without Umbraco content nodes
- **Address lookup:** pluggable providers (GetAddress.io built-in) for postcode lookup and autocomplete

### Payments (10 Built-in Providers)

- **Stripe:** cards, Apple Pay, Google Pay, Link, Amazon Pay, PayPal, Klarna
- **PayPal:** PayPal Checkout and Pay Later
- **Braintree:** cards (3DS), PayPal, Apple Pay, Google Pay, Venmo, EU local methods
- **WorldPay:** Access Worldpay cards (3DS), Apple Pay, Google Pay
- **Amazon Pay:** Amazon Checkout v2
- **Mollie:** hosted checkout plus iDEAL, Bancontact, Klarna, EPS, Przelewy24, bank transfer
- **Quickpay:** Payment Window, cards, MobilePay, Klarna, ViaBill
- **Revolut:** Revolut Checkout (Revolut Pay, cards, Apple Pay, Google Pay)
- **Shop Pay:** Shopify Commerce Components widget integration
- **Manual:** backoffice payment recording & B2B Purchase Orders
- Saved payment methods (vaulting), payment links, refunds, and invoice reminders

### Shipping & Fulfilment

- **Flat rate:** configurable cost, weight tiers, and postcode rules per warehouse
- **Live carrier rates:** **UPS**, **FedEx**, **DHL Express**, **EasyPost** (multi-carrier), and **Shipmondo** (Nordic/EU multi-carrier)
- **ShipBob:** 3PL fulfilment for order submission, webhook status updates, product and inventory sync
- **Supplier Direct:** CSV-based fulfilment via SFTP/FTP/email to supplier warehouses
- Multi-warehouse inventory with priority-based warehouse selection, region restrictions, and pluggable order grouping strategies

### Tax (4 Built-in Providers)

- **Manual:** tax groups with country/state rate overrides
- **Avalara AvaTax:** real-time tax calculation & transaction recording
- **Stripe Tax:** real-time tax calculation via Stripe Tax
- **TaxJar:** real-time sales tax calculation via TaxJar API v2
- Proportional shipping tax calculation for EU/UK VAT compliance

### Products & Catalogue

- Variants and non-variant add-ons with price/cost/SKU adjustments
- **Digital products:** secure HMAC-signed downloads, expiry, download limits
- **Product feeds:** Google Shopping / product feed generation
- **Product import:** CSV import and sync

### Customers & Orders

- **Customer segments:** manual and automated (spend, order count, location, tags)
- **Discount engine:** percentage, fixed amount, buy X get Y, free shipping, segment targeting, usage limits
- **Supplier / vendor management:** supplier records with vendor-based order grouping

### Multi-Currency

- Live exchange rates (Frankfurter built-in, pluggable providers)
- Automatic country-to-currency mapping with rate locking at checkout

### UCP (Universal Commerce Protocol)

Expose your store to AI agents. [UCP](https://ucp.dev/) is an open standard co-developed by Google, Shopify, Stripe, Visa, Mastercard and 25+ partners that lets AI agents browse products, build carts, and complete checkout on behalf of users. Merchello implements UCP `v2026-08-25` as a protocol adapter, including discovery manifest, catalog search/lookup, carts, persistent checkout sessions with idempotency, buyer consent, AP2 mandates, discount and shipping extensions, RFC 9421 request signing, signed order webhooks (ES256), and agent authentication.

### Umbraco.AI Integration

Install the optional [`Umbraco.Community.Merchello.AI`](https://www.nuget.org/packages/Umbraco.Community.Merchello.AI) companion package for native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) support, including backend & frontend entity adapters (Products, Orders, Customer Segments, Discounts, Emails, Upsells), 11 permission-gated read-only Copilot tools across 5 scopes, and the `MerchelloKnowledgeSet`. Core Merchello carries zero runtime dependency on `Umbraco.AI`.

### Backoffice & Operations

- **Store Modes & Setup Wizard:** streamlined **Simple Mode** for single-warehouse stores and **Advanced Mode** for multi-warehouse, supplier, and 3PL operations (existing v1.x stores stay in Advanced Mode automatically)
- **Reporting:** sales breakdown, best sellers, gross profit, dashboard KPIs, CSV export
- **Email system:** MJML templates, token replacement, configurable per notification topic
- **Webhooks:** outbound webhooks with HMAC signing, retry queue, 36 event topics
- **Invoice reminders:** automated overdue invoice reminder sequences
- **Health checks:** 5 built-in health checks for go-live configuration readiness and catalog diagnostics
- **Rate limiting & security:** built-in endpoint rate limiting, dedicated `Merchello.Section` authorization, Data Protection encryption at rest for provider secrets and webhook credentials (`Secret`, `AuthHeaderValue`, custom `Headers`), and SSRF protection on outbound webhooks
- **Order source tracking:** orders tagged by source (web, backoffice, API, POS, draft, UCP) for analytics

### Pluggable Architecture

Build your own providers for payments, shipping, tax, fulfilment, exchange rates, address lookup, order grouping, email attachments, product feeds, health checks, and backoffice actions.

### Coming Soon

Database tables are in place for these features, and implementation is in progress.

- **Gift cards:** purchasable and redeemable gift card support
- **Subscriptions:** recurring billing and subscription management
- **Returns / RMA:** return requests and returns management
- **Audit trail:** activity logging and timeline tracking
- **Customer account portal:** self-service order history, saved addresses, profile management
- **Product search:** pluggable search with faceted filtering and autocomplete

## License

See [LICENSE](../LICENSE) for details.
