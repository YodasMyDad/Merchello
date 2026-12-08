---
title: Home
description: Enterprise ecommerce for Umbraco 17 LTS (v2) and Umbraco 18 (v3). Quick start, storefront walkthrough, visual showcase, and complete developer documentation for Merchello.
hide:
  - navigation
  - toc
---

<div class="merch-hero" markdown="1">
<div class="merch-hero__grid" markdown="1">
<div markdown="1">
<div class="merch-hero__eyebrow">
  <span class="merch-pill merch-pill--accent">Umbraco 17 LTS &middot; v2.x</span>
  <span class="merch-pill merch-pill--emerald">Umbraco 18 &middot; v3.x</span>
  <span class="merch-pill">.NET 10 &middot; Open Source</span>
</div>

<h1>Enterprise ecommerce, built <span class="merch-gradient-text">natively for Umbraco.</span></h1>

<p class="merch-hero__lead">
  Merchello runs inside your Umbraco site and shared database, pairing a full backoffice commerce suite, a self-hosted Shopify-style checkout, a built-in OAuth 2.1 MCP server with guarded AI setup, native Umbraco.AI tools, and visual Umbraco Automate workflows with 100% control over your storefront HTML, CSS, and content model.
</p>

<div class="merch-hero__actions">
  <a class="merch-btn merch-btn--primary" href="getting-started/installation/">Get Started &rarr;</a>
  <a class="merch-btn merch-btn--ghost" href="getting-started/starter-site-walkthrough/">Tour the Starter Site</a>
  <a class="merch-btn merch-btn--ghost" href="https://github.com/YodasMyDad/Merchello">GitHub</a>
</div>
</div>

<div class="merch-hero__visual" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/analytics</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Analytics Dashboard in Umbraco 17](assets/screenshots/backoffice-analytics.png)

</figure>
</div>
</div>

<div class="merch-hero__stats">
  <div class="merch-stat">
    <span class="merch-stat__value">10</span>
    <span class="merch-stat__label">Built-in Payment Gateways</span>
  </div>
  <div class="merch-stat">
    <span class="merch-stat__value">6</span>
    <span class="merch-stat__label">Shipping Carriers + Flat Rate</span>
  </div>
  <div class="merch-stat">
    <span class="merch-stat__value">4</span>
    <span class="merch-stat__label">Tax Calculation Engines</span>
  </div>
  <div class="merch-stat">
    <span class="merch-stat__value">12</span>
    <span class="merch-stat__label">Pluggable Extension Points</span>
  </div>
  <div class="merch-stat">
    <span class="merch-stat__value">Zero CDN</span>
    <span class="merch-stat__label">Self-Hosted Lit Checkout</span>
  </div>
</div>
</div>

## See Merchello in Action

Explore what you get out of the box with the Starter Site, built-in `/checkout`, and the Umbraco Merchello backoffice section. Click any screenshot to inspect it full-size.

=== ":material-storefront-outline: Storefront"

    Your Umbraco Razor views render Best Sellers, faceted categories, virtual product pages (`/{slug}`), variant selectors, live stock, and cookie-backed baskets, powered by clean services and REST APIs.

    <div class="merch-gallery">
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">https://your-store.com/</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/storefront-home.png" alt="Starter Site Homepage Best Sellers" loading="lazy" />
        <figcaption><strong>Homepage &amp; Multi-Currency Header:</strong> Country picker, tax-inclusive display prices, and live Best Sellers from <code>IReportingService</code>.</figcaption>
      </figure>
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">https://your-store.com/classic-cotton-tee</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/storefront-product-detail.png" alt="Virtual Product Detail Page" loading="lazy" />
        <figcaption><strong>Virtual Product Pages:</strong> Root-level URL routing with zero CMS content-node bloat, multi-image galleries, variants, and real-time availability.</figcaption>
      </figure>
    </div>

=== ":material-credit-card-check-outline: Built-In Checkout"

    Link your basket button to `/checkout` and Merchello renders a complete, self-hosted single-page checkout with live carrier rates, automatic discounts, order bumps, express wallets, and signed confirmation receipts.

    <div class="merch-gallery">
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">https://your-store.com/checkout</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/checkout-single-page.png" alt="Built-In Single-Page Checkout" loading="lazy" />
        <figcaption><strong>Single-Page Checkout:</strong> Contact, delivery, live/flat shipping methods, automatic discounts, inline order bumps, and all 10 payment providers.</figcaption>
      </figure>
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">https://your-store.com/checkout/confirmation/inv-0113</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/checkout-confirmation.png" alt="Order Confirmation Receipt" loading="lazy" />
        <figcaption><strong>Signed Confirmation Receipt:</strong> Data Protection-verified confirmation tokens, itemized totals, tax breakdown, and instant digital downloads.</figcaption>
      </figure>
    </div>

=== ":material-package-variant-closed: Backoffice Operations"

    Manage orders, multi-warehouse split shipments, variants, inventory, and B2B invoices natively inside Umbraco 17 &amp; 18, with real-time SignalR editing presence and Simple or Enterprise store modes.

    <div class="merch-gallery">
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">/umbraco/section/merchello/orders</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/backoffice-orders-list.png" alt="Merchello Orders List" loading="lazy" />
        <figcaption><strong>Orders &amp; Multi-Currency Ledger:</strong> Today KPIs, outstanding balances, and locked presentment + store-currency conversions.</figcaption>
      </figure>
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">/umbraco/section/merchello/orders/inv-0116</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/backoffice-order-detail.png" alt="Multi-Warehouse Order Detail" loading="lazy" />
        <figcaption><strong>Multi-Warehouse Fulfilment:</strong> Automatic per-warehouse order grouping, shipment tracking, locked FX provenance, and live SignalR presence.</figcaption>
      </figure>
    </div>

=== ":material-puzzle-outline: Providers & Growth"

    Install built-in gateways, live shipping carriers, automated tax engines, 3PL fulfilment, discounts, upsells, and customer segments without writing boilerplate glue code.

    <div class="merch-gallery">
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">/umbraco/section/merchello/providers/payments</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/backoffice-providers-payments.png" alt="Merchello Payment Providers Hub" loading="lazy" />
        <figcaption><strong>10 Built-In Payment Gateways:</strong> Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, and Manual / Purchase Order.</figcaption>
      </figure>
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">/umbraco/section/merchello/upsells</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/backoffice-upsells.png" alt="Merchello Upsells Workspace" loading="lazy" />
        <figcaption><strong>Conversion &amp; Growth Tools:</strong> Inline cross-sells, checkout order bumps, interstitials, post-purchase one-click offers, discounts, and segments.</figcaption>
      </figure>
    </div>

=== ":material-robot-outline: Built-In MCP & AI Setup"

    Connect Claude.ai, ChatGPT, Claude Desktop, Cursor, or Claude Code directly to your running store over OAuth 2.1 + PKCE with 63 tools, 7 resources, and 8 guided prompts. Every write is staged as a diff-previewed Backoffice proposal, and payment secrets never touch an LLM.

    <div class="merch-gallery">
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root/edit/root?tab=mcp</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/backoffice-mcp-settings.png" alt="Merchello Built-In MCP Server Settings and Diagnostics" loading="lazy" />
        <figcaption><strong>Built-In MCP Server &amp; Diagnostics:</strong> One-click self-test (63 tools, 7 resources, 8 prompts), Quick Connect instructions, connected OAuth apps, scoped API keys, and staged proposal queue.</figcaption>
      </figure>
      <figure class="merch-shot">
        <div class="merch-shot__chrome">
          <span class="merch-shot__dots"><span></span><span></span><span></span></span>
          <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root/edit/root?tab=mcp&amp;mcpProposal=...</span>
          <span class="merch-shot__zoom-hint">Click to zoom</span>
        </div>
        <img src="assets/screenshots/backoffice-mcp-proposal-diff.png" alt="Merchello Guarded AI Action Proposal Diff Review" loading="lazy" />
        <figcaption><strong>Guarded AI Write Proposals:</strong> Field-level before/after diffs, optimistic concurrency checks, and typed Backoffice confirmation (<code>APPLY SETUP</code>) before anything changes in the database.</figcaption>
      </figure>
    </div>

## Choose Your Starting Point

<div class="grid cards" markdown="1">

-   :material-rocket-launch:{ .lg .middle .merch-icon } **Start a Brand-New Store**

    ---

    Spin up a complete working Umbraco storefront with Best Sellers, faceted categories, virtual product pages, basket, and uSync starter content in two commands.

    [:octicons-arrow-right-24: Install Starter Site](getting-started/installation.md#option-1-starter-site-template-new-projects) &nbsp;&middot;&nbsp; [Walkthrough](getting-started/starter-site-walkthrough.md)

-   :material-puzzle-plus:{ .lg .middle .merch-icon } **Add to an Existing Umbraco Site**

    ---

    Install the NuGet package into your existing Umbraco 17 LTS or 18 project. Merchello shares your database and adds the backoffice, APIs, routing, and `/checkout`.

    [:octicons-arrow-right-24: Install NuGet Package](getting-started/installation.md#option-2-nuget-package-existing-project) &nbsp;&middot;&nbsp; [Build Your Store](getting-started/build-your-store.md)

-   :material-update:{ .lg .middle .merch-icon--emerald } **Upgrade v1.x or Umbraco 17 &rarr; 18**

    ---

    Moving an existing Merchello store to `v2.x` (Umbraco 17 LTS) or `v3.x` (Umbraco 18)? Review breaking changes, security defaults, and migration steps first.

    [:octicons-arrow-right-24: Read the Upgrading Guide](getting-started/upgrading.md)

</div>

## Quick Start

Merchello ships one dedicated major release line per Umbraco major version. All 7 NuGet packages ship in lockstep on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) and [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases):

| Merchello Version | Umbraco CMS | `Umbraco.AI.Core` (optional) | `Umbraco.Automate.Core` (optional) | Branch |
| --- | --- | --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `[17.6.0, 18.0.0)` | `v17/main` *(tracked by `main`)* |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `[18.6.0, 19.0.0)` | `v18/main` |

=== "Starter Site Template"

    Includes a complete Umbraco project with Merchello pre-wired, sample Razor views (Home, Category, Product, Basket), 8 ViewComponents, and uSync starter content.

    ```bash
    # Umbraco 17 LTS (use 3.4.0 for Umbraco 18)
    dotnet new install Umbraco.Community.Merchello.StarterSite@2.4.0
    dotnet new merchello-starter -n MyStore
    ```

=== "Existing Umbraco Site"

    Adds the Merchello backoffice section, shared EF Core tables/migrations, REST APIs, virtual product routing, and built-in `/checkout/*` views; you build your own Home, Category, Product, and Basket views.

    ```bash
    # Umbraco 17 LTS (use 3.4.0 / Umbraco.AI 18.* / Umbraco.Automate 18.* for Umbraco 18)
    dotnet add package Umbraco.Community.Merchello --version 2.4.0

    # Optional: Native Umbraco.AI Copilot tools, entity adapters & knowledge set
    dotnet add package Umbraco.AI --version 17.*
    dotnet add package Umbraco.Community.Merchello.AI --version 2.4.0

    # Optional: Native Umbraco Automate workflows (28 triggers, 25 actions, human approvals)
    dotnet add package Umbraco.Automate --version 17.*
    dotnet add package Umbraco.Community.Merchello.Automate --version 2.4.0
    ```

    Register Merchello in `Program.cs` and add minimal local `appsettings.json` (store currency, shipping country, branding, and display toggles are configured in the first-run **Setup Wizard** and **Merchello > Settings**):

    ```csharp
    using Merchello;

    builder.CreateUmbracoBuilder()
        .AddBackOffice()
        .AddWebsite()
        .AddComposers()
        .AddMerchello()
        .Build();
    ```

    ```json
    {
      "Merchello": {
        "InstallSeedData": true
      }
    }
    ```

## The 5-Step Storefront Journey

Building a custom storefront on Merchello follows five clear steps from `dotnet add package` to production launch:

<div class="merch-journey">
  <a class="merch-step-card" href="getting-started/installation/">
    <span class="merch-step-card__num">1</span>
    <span class="merch-step-card__title">Install &amp; Configure</span>
    <p class="merch-step-card__desc">Add the package, complete the Setup Wizard (Simple or Advanced Mode), and load local Seed Data.</p>
  </a>
  <a class="merch-step-card" href="getting-started/build-your-store/">
    <span class="merch-step-card__num">2</span>
    <span class="merch-step-card__title">Model &amp; Route Products</span>
    <p class="merch-step-card__desc">Query collections in Razor and add <code>Products/Default.cshtml</code> for automatic virtual product URLs.</p>
  </a>
  <a class="merch-step-card" href="storefront/price-display/">
    <span class="merch-step-card__num">3</span>
    <span class="merch-step-card__title">Display Prices &amp; Stock</span>
    <p class="merch-step-card__desc">Render tax-inclusive, multi-currency prices and location-aware stock via Storefront Context.</p>
  </a>
  <a class="merch-step-card" href="shopping/basket-api/">
    <span class="merch-step-card__num">4</span>
    <span class="merch-step-card__title">Wire Basket &amp; Mini-Cart</span>
    <p class="merch-step-card__desc">Connect Add to Basket, quantity updates, and a header cart badge via the Storefront Basket API.</p>
  </a>
  <a class="merch-step-card" href="getting-started/go-live-checklist/">
    <span class="merch-step-card__num">5</span>
    <span class="merch-step-card__title">Brand Checkout &amp; Launch</span>
    <p class="merch-step-card__desc">Style <code>/checkout</code> in Store Settings, connect live payment/shipping/tax providers, and run Health Checks.</p>
  </a>
</div>

## Explore the Documentation

<div class="grid cards" markdown="1">

-   :material-compass-outline:{ .lg .middle .merch-icon } **Onboarding &amp; Architecture**

    ---

    Learn how Merchello splits editorial CMS content from commerce data, explore the Starter Site, populate local seed data, and prepare for launch.

    [Installation](getting-started/installation.md) &middot; [How It Works](getting-started/project-structure.md) &middot; [Build Your Store](getting-started/build-your-store.md) &middot; [Starter Site](getting-started/starter-site-walkthrough.md) &middot; [Seed Data](getting-started/seed-data.md) &middot; [Headless &amp; SPA](getting-started/headless-spa-guide.md) &middot; [Go-Live Checklist](getting-started/go-live-checklist.md)

-   :material-tag-multiple-outline:{ .lg .middle .merch-icon } **Catalogue, Pricing &amp; Cart**

    ---

    Two-level `ProductRoot` / `Product` variants, add-on modifiers, digital downloads, collections, faceted filters, CSV sync, and multi-currency storefront pricing.

    [Products](products/products-overview.md) &middot; [Variants &amp; Add-ons](products/variants-and-options.md) &middot; [Routing](products/product-routing.md) &middot; [Price Display](storefront/price-display.md) &middot; [Basket API](shopping/basket-api.md) &middot; [CSV Sync](products/product-import-export.md)

-   :material-cart-check:{ .lg .middle .merch-icon } **Checkout &amp; Conversion**

    ---

    Self-hosted Light-DOM Lit checkout with Razor slot injection, express wallets, guest &amp; member auth, discounts, upsells, and abandoned cart recovery.

    [Checkout Flow](checkout/checkout-flow.md) &middot; [Customizing Views](checkout/checkout-razor.md) &middot; [Express Checkout](checkout/express-checkout.md) &middot; [Discounts](discounts/discounts-overview.md) &middot; [Upsells](upsells/upsells-overview.md) &middot; [Abandoned Cart](checkout/abandoned-cart.md)

-   :material-bank-transfer:{ .lg .middle .merch-icon } **Payments, Shipping &amp; Tax**

    ---

    **10** payment providers (with manual capture, void & webhook reconciliation), **6** shipping providers (flat-rate + live carriers), **4** tax engines (with B2B exemptions), proportional shipping tax, saved cards, and role-capped refunds.

    [Payments](payments/payment-system-overview.md) &middot; [Payment Providers](payments/payment-providers.md) &middot; [Shipping](shipping/shipping-overview.md) &middot; [Tax](tax/tax-overview.md) &middot; [Multi-Currency](multi-currency/multi-currency-overview.md)

-   :material-warehouse:{ .lg .middle .merch-icon } **Orders, Customers &amp; Fulfilment**

    ---

    Multi-warehouse order grouping, inventory movement ledger, granular RBAC permissions, GDPR DSAR exports &amp; PII erasure, customer merging, B2B statements, ShipBob 3PL, Supplier Direct, MJML emails, and webhooks.

    [Orders](orders/orders-overview.md) &middot; [Customers &amp; GDPR](customers/gdpr-and-privacy.md) &middot; [Permissions (RBAC)](store-configuration/permissions-and-rbac.md) &middot; [Fulfilment](fulfilment/fulfilment-overview.md) &middot; [Reporting](reporting/reporting-overview.md) &middot; [Webhooks](webhooks/webhooks-overview.md)

-   :material-robot-outline:{ .lg .middle .merch-icon--emerald } **AI &amp; Agents**

    ---

    Native `Umbraco.AI` companion package (6 entity adapters, 18 RBAC Copilot tools, 7 scopes, `MerchelloKnowledgeSet`), built-in OAuth 2.1 MCP server (63 tools, guarded proposals, zero-secret provider handoff), and Universal Commerce Protocol (UCP).

    [AI Overview](ai/index.md) &middot; [Umbraco.AI](ai/umbraco-ai.md) &middot; [Copilot Tools](ai/umbraco-ai-copilot-tools.md) &middot; [Built-In MCP Server](ai/mcp-server.md) &middot; [Developer Setup with AI](ai/developer-setup-with-ai.md) &middot; [UCP](ucp/ucp-overview.md)

-   :material-flash-outline:{ .lg .middle .merch-icon--emerald } **Visual Workflow Automation**

    ---

    Native `Umbraco.Automate` companion package with **28 triggers**, **25 actions**, branching outcomes, human approvals, 4 Backoffice pickers, Service Account RBAC, opt-in financial guardrails with store-currency refund caps, and zero-PII GDPR erasure.

    [Automation Overview](automation/index.md) &middot; [Installation](automation/installation.md) &middot; [Security &amp; RBAC](automation/security-and-permissions.md) &middot; [Triggers](automation/triggers.md) &middot; [Actions](automation/actions.md) &middot; [Recipes](automation/recipes.md)

-   :material-code-braces-box:{ .lg .middle .merch-icon } **Extending &amp; APIs**

    ---

    12 `ExtensionManager` plugin interfaces, prioritized notification system, custom Backoffice actions, Google/OpenAI product feeds, Storefront/Checkout/Admin REST APIs, and collision-free OpenAPI docs.

    [Extension Manager](extending/extension-manager.md) &middot; [Notifications](notifications/notification-system.md) &middot; [Actions System](advanced/actions-system.md) &middot; [Product Feeds](product-feeds/product-feeds-overview.md) &middot; [API Reference](api/storefront-api.md) &middot; [OpenAPI](api/openapi-swagger.md)

</div>
