---
description: Pre-launch production checklist for Merchello stores covering currency lock, Data Protection keys, live payments and webhooks, shipping and tax verification, email, permissions, and health checks.
---

# Go-Live Checklist

<p class="merch-lead">
  Run through this checklist before pointing production traffic at your Merchello store. Most launch-day issues come from missed sandbox toggles, ephemeral ASP.NET Core Data Protection keys, or missing webhook secrets.
</p>

!!! tip "Automate pre-launch checks with Merchello MCP"
    If you have connected Claude, ChatGPT, or an IDE assistant to Merchello's [Built-In MCP Server](../ai/mcp-server.md), run the `go_live_checklist` guided prompt to audit health checks, payment provider test modes, shipping, tax, and email configuration automatically before launch.

## 1. Store Configuration & Currency Lock

- [ ] **Disable seed data:** Set `"Merchello:InstallSeedData": false` in production configuration and verify no sample products, customers, or test orders remain in the database.
- [ ] **Lock in `StoreCurrencyCode`:** Confirm your ISO 4217 base currency in **Merchello > Settings**. Merchello **locks `StoreCurrencyCode` permanently once the first invoice is created**.
- [ ] **Set `WebsiteUrl`:** Configure your canonical `https://` production URL (e.g. `https://shop.example.com`) under **Merchello > Settings > Store**. Used for email links, email logo URLs, digital download links, payment return URLs, and UCP discovery.
- [ ] **Complete store identity & policies:** Populate Store Name, Contact Email, Phone, Physical Address, Logo (under **Store**) and Terms/Privacy URLs & modal content (under **Policies**) in **Merchello > Settings**.
- [ ] **Verify storefront display settings:** Confirm `DisplayPricesIncTax`, `ShowStockLevels`, and `LowStockThreshold` in **Merchello > Settings**.

## 2. Security & Data Protection

- [ ] **Persist and share ASP.NET Core Data Protection keys:** Configure persistent shared key storage (Azure Blob Storage + Key Vault, Redis, SQL, or a mounted volume) for containers, Kubernetes, Azure App Service, or multi-node hosting.

!!! warning "Why persistent Data Protection keys are mandatory in containers & multi-node hosting"
    Merchello encrypts saved provider credentials, webhook signing secrets/auth headers, Supplier Direct FTP/SFTP passwords, UCP signing keys, and `Merchello.ConfirmationToken` order-confirmation cookies using ASP.NET Core Data Protection. If keys are ephemeral or not shared across nodes, saved secrets fail to decrypt after restarts and order confirmation pages fail validation behind load balancers.

- [ ] **Configure `Merchello:DownloadTokenSecret` (digital products):** Supply a cryptographically random secret of **at least 32 characters** via environment variables or a secret store (`DownloadLinkFactory` fails closed if unset or shorter than 32 characters).

```bash
# Example: generate a 64-character hex secret (Linux/macOS/Git Bash)
openssl rand -hex 32
```

- [ ] **Enforce HTTPS & check outbound URLs:** Outbound HTTP clients (webhooks, CSV product image imports, UCP) disable auto-redirects and block private/loopback IP ranges at connect time. Confirm all configured webhook endpoints use final `https://` URLs with no `301`/`302` hops.
- [ ] **Review Built-In MCP Server access:** Under **Merchello > Settings > AI & MCP**, either keep MCP disabled if unused in production (or set `"Merchello:Mcp:AllowEnable": false` in production `appsettings.json`), or verify **Public Base URL** uses your production `https://` origin, remove temporary dev tunnels/test OAuth grants, and keep **Allow AI Write Proposals** scoped only to trusted operators.
- [ ] **Headless / SPA deployments only:** Confirm `"Merchello:EnableCheckout": false` and `"Merchello:EnableProductRendering": false` are set as needed, **Store Website URL** matches your SPA origin, and either a same-origin reverse proxy **or** explicit CORS (`AllowCredentials()`) + `"Merchello:Cookies": { "SameSite": "None" }` + `ConfigureApplicationCookie` is configured over HTTPS (see the [Headless & SPA Guide](./headless-spa-guide.md)).

## 3. Payments

- [ ] **Switch providers out of Test / Sandbox Mode:** In **Merchello > Providers > Payments**, disable Test Mode and enter live API credentials (e.g. Stripe `sk_live_*`/`pk_live_*`, PayPal live Client ID/Secret). Merchello automatically validates Stripe (`sk_live_`/`pk_live_`/`rk_live_` vs `*_test_`) and Mollie (`live_*` vs `test_*`) key prefixes against Test Mode on save and rejects mismatches.
- [ ] **Register production webhooks & signing secrets:** Point each active gateway to `https://your-site.com/umbraco/merchello/webhooks/payments/{alias}` and save its live signing secret in Merchello (see [Built-in Payment Providers](../payments/payment-providers.md)).
- [ ] **Review Purchase Order availability:** The built-in Manual Payment provider shows **Purchase Order** in checkout by default. Unless you want B2B customers placing PO orders online, disable **Purchase Order** in checkout under **Merchello > Providers > Payments > Manual Payment**.
- [ ] **Check multi-currency & express wallet setup:** Map Braintree Merchant Account IDs for every non-default currency you charge, and complete domain verification for Apple Pay where enabled.

## 4. Shipping & Tax

- [ ] **Verify warehouse origin addresses & service regions:** Check street, city, postal code, country, and included/excluded delivery regions on every warehouse (or your Simple Mode shipping origin).
- [ ] **Check product weights & package dimensions:** Live carriers (FedEx, UPS, DHL Express, EasyPost, Shipmondo) require accurate weights and box dimensions (see [Package Configuration](../shipping/package-configuration.md)).
- [ ] **Switch carriers & external tax providers to `production`:** Move live shipping carriers and external tax providers (Avalara AvaTax, Stripe Tax, TaxJar) from `sandbox` to `production` and run **Test Connection**.
- [ ] **Keep Manual tax rates configured as fallback:** Even when using Avalara, Stripe Tax, or TaxJar, maintain accurate [Manual Tax Rates](../tax/tax-overview.md) so checkout can gracefully fall back to estimated rates if an external API is temporarily unreachable.
- [ ] **Verify shipping tax configuration:** Confirm your [Shipping Tax](../tax/shipping-tax.md) mode (`NotTaxed`, `FixedRate`, `Proportional`, or `ProviderCalculated`) matches local VAT/sales tax rules.

## 5. Email, Recovery & Reminders

- [ ] **Configure production SMTP / email transport:** Configure Umbraco's SMTP settings (or custom `IEmailSender`), set `DefaultFromAddress` and `DefaultFromName` in **Merchello > Settings > Email**, and verify SPF/DKIM/DMARC DNS records.
- [ ] **Send test emails:** Open **Merchello > Emails**, review active topics (order confirmation, shipping, refunds, digital downloads), and send a test email to an external inbox.
- [ ] **Confirm background automation schedules:** Review Abandoned Cart delays, Invoice Reminder schedules, and `Merchello:Checkout:UnpaidInvoiceExpirationHours` (default `24` hours; see [Configuration Reference](./configuration-reference.md)).

## 6. Backoffice Permissions & Health Checks

- [ ] **Grant `Merchello` section access to non-Admin groups:** Administrators receive access automatically, but Editors, Store Managers, Fulfillment staff, and Management API service users must be granted **Merchello** (`Merchello.Section`) under **Settings > User Groups** (otherwise `/umbraco/api/v1/*` returns `403 Forbidden`).
- [ ] **Run all Health Checks:** Open **Merchello > Health Checks** and run every built-in check (`store-configuration-readiness`, `v1-upgrade-readiness`, `products-missing-warehouses`, `unpublished-products`, `products-missing-images`, `option-values-missing-media`). Resolve all `Error` items and review every `Warning` (see [Health Checks](../health-checks/health-checks.md)).
- [ ] **Verify live end-to-end smoke test:** Place one low-value real order on production, verify the payment webhook marks the invoice **Paid**, confirm the confirmation page and email arrive cleanly, then issue a refund and inspect logs for zero warnings or errors.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/health-checks</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Health Checks Dashboard](../assets/screenshots/backoffice-health-checks.png){ loading=lazy }

<figcaption><strong>Pre-Launch Diagnostics:</strong> Run all built-in Health Checks in one click to catch go-live configuration issues, missing warehouses, unpublished variants, or missing product imagery before launch.</figcaption>
</figure>

## Related Guides

<div class="grid cards" markdown="1">

-   :material-tune-variant:{ .lg .middle .merch-icon } **[Configuration Reference](./configuration-reference.md)**

    ---

    Production `appsettings.json` recipe and all 18 settings sections.

-   :material-credit-card-outline:{ .lg .middle .merch-icon } **[Built-in Payment Providers](../payments/payment-providers.md)**

    ---

    Webhook URLs, required events, and live credential fields for all 10 providers.

-   :material-heart-pulse:{ .lg .middle .merch-icon--emerald } **[Health Checks](../health-checks/health-checks.md)**

    ---

    Built-in store diagnostics and writing custom `IHealthCheck` checks.

-   :material-clock-check-outline:{ .lg .middle .merch-icon } **[Background Jobs](../background-jobs/background-jobs.md)**

    ---

    Schedules and monitoring for all 20 hosted background workers.

</div>
