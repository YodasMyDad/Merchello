---
description: Pre-launch production checklist for Merchello stores covering currency lock, Data Protection keys, live payments and webhooks, shipping and tax verification, email, permissions, and health checks.
---

# Go-Live Checklist

<p class="merch-lead">
  Run through this checklist before pointing production traffic at your Merchello store. Most launch-day issues come from missed sandbox toggles, ephemeral ASP.NET Core Data Protection keys, or missing webhook secrets.
</p>

!!! tip "Automate pre-launch checks with Merchello MCP"
    Connected to Merchello's [Built-In MCP Server](../ai/mcp-server.md)? Run the `go_live_checklist` guided prompt to audit health checks, provider test modes, shipping, tax, and email automatically.

## 1. Store Configuration & Currency Lock

- [ ] **Disable seed data:** Set `"Merchello:InstallSeedData": false` in production and confirm no sample products, customers, or test orders remain.
- [ ] **Lock `StoreCurrencyCode`:** Confirm your ISO 4217 base currency in **Merchello > Store Settings** — it locks permanently once the first invoice exists.
- [ ] **Set `WebsiteUrl`:** Configure your canonical `https://` URL under **Store Settings > Store** (used for email links/logos, digital downloads, payment return URLs, and UCP discovery).
- [ ] **Complete identity, policies & display flags:** Fill Store Name, Email, Phone, Address, Logo, Terms/Privacy URLs & modal content (**Policies**), and verify `DisplayPricesIncTax`, `PricesIncludeTax`, `ShowStockLevels`, and `LowStockThreshold`.
- [ ] **Multi-store setups only:** Verify every store under **Merchello > Stores** has its production **Domains & Routing** (hostnames / path prefixes / Umbraco site roots), per-store `WebsiteUrl` & currency lock, per-store **User Group** access restrictions, and store-scoped webhook URLs (`/umbraco/merchello/webhooks/payments/{alias}/{storeKey}` and `/fulfilment/{key}/{storeKey}`) for any **Store Override** providers ([Multi-Store Guide](../global-commerce/multi-store.md)).

## 2. Security & Data Protection

- [ ] **Persist and share ASP.NET Core Data Protection keys:** Configure persistent shared key storage (Azure Blob Storage + Key Vault, Redis, SQL, or mounted volume) for containers, Kubernetes, App Service, or multi-node hosting.

!!! warning "Why persistent Data Protection keys are mandatory in containers & multi-node hosting"
    Merchello encrypts provider credentials, webhook signing secrets/auth headers, Supplier Direct FTP/SFTP passwords, UCP signing keys, and `Merchello.ConfirmationToken` cookies with ASP.NET Core Data Protection. Ephemeral or unshared keys break secret decryption on restart and order confirmation cookies behind load balancers.

- [ ] **Configure `Merchello:DownloadTokenSecret` (digital products):** Provide a cryptographically random secret (**≥ 32 characters**, e.g. `openssl rand -hex 32`) via environment variables or Key Vault (`DownloadLinkFactory` fails closed otherwise).
- [ ] **Enforce HTTPS & check outbound URLs:** Outbound clients (webhooks, image imports, UCP) disable auto-redirects and block private/loopback IP ranges; confirm webhook endpoints use final `https://` URLs with no `301`/`302` hops.
- [ ] **Review Built-In MCP Server:** In **Store Settings > AI & MCP**, keep MCP disabled if unused (or set `"Merchello:Mcp:AllowEnable": false`), or verify production `PublicBaseUrl`, revoke dev tunnels/test grants, and restrict **Allow AI Write Proposals**.
- [ ] **Headless / SPA deployments only:** Verify `EnableCheckout` / `EnableProductRendering`, **Website URL**, and either a same-origin proxy **or** explicit CORS (`AllowCredentials()`) + `"Merchello:Cookies": { "SameSite": "None" }` + `ConfigureApplicationCookie` over HTTPS ([Headless & SPA Guide](./headless-spa-guide.md)).

## 3. Payments

- [ ] **Disable Test / Sandbox Mode:** Enter live credentials under **Merchello &rarr; Configuration &amp; Developer &rarr; Providers &rarr; Payments**. Key prefixes are validated automatically against Test Mode on save for **5 providers**: Stripe (`*_live_` vs `*_test_`), Mollie (`live_` vs `test_`), Nets Easy (`live-*-key-` vs `test-*-key-`), Revolut (`sk_sandbox_` vs live `sk_`), and Amazon Pay (`LIVE-` vs `SANDBOX-`).
- [ ] **Register production webhooks & signing secrets:** Point active gateways to `https://your-site.com/umbraco/merchello/webhooks/payments/{alias}` (or `/{alias}/{storeKey}` for store overrides) and save live signing secrets ([Built-in Payment Providers](../payments/payment-providers.md)).
- [ ] **Review Purchase Order availability:** Disable **Purchase Order** in checkout under **Providers > Payments > Manual Payment** unless B2B customers should place PO orders online.
- [ ] **Check multi-currency & express wallets:** Map Braintree Merchant Account IDs per currency and verify Apple Pay domains where enabled.

## 4. Shipping & Tax

- [ ] **Verify warehouse origin addresses & service regions:** Check street, city, postal code, country, and included/excluded regions on every warehouse (or Simple Mode shipping origin).
- [ ] **Check product weights & package dimensions:** Live carriers (FedEx, UPS, DHL Express, EasyPost, Shipmondo) require accurate weights and box dimensions ([Shipping Overview](../shipping/shipping-overview.md)).
- [ ] **Switch carriers & external tax providers to `production`:** Move live carriers and Avalara / Stripe Tax / TaxJar to `production` and run **Test Connection**.
- [ ] **Keep Manual tax rates configured as fallback** ([Tax Overview](../tax/tax-overview.md)) and confirm [Shipping Tax](../tax/shipping-tax.md) mode (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`) matches local tax rules.

## 5. Email, Recovery & Reminders

- [ ] **Configure production SMTP / `IEmailSender`:** Set `DefaultFromAddress` and `DefaultFromName` in **Store Settings > Email** and verify SPF/DKIM/DMARC DNS records.
- [ ] **Send test emails** from **Merchello > Emails** across active topics (order confirmation, shipping, refunds, digital downloads) to an external inbox.
- [ ] **Confirm background schedules:** Review Abandoned Cart delays, Invoice Reminder schedules, and `Merchello:Checkout:UnpaidInvoiceExpirationHours` (`24h` default).

## 6. Backoffice Permissions & Health Checks

- [ ] **Grant `Merchello.Section` & granular verbs to non-Admin groups** under **Users > User Groups** (otherwise `/umbraco/api/v1/*` returns `403 Forbidden`).
- [ ] **Run all 6 Health Checks** under **Merchello > Health Checks** (`store-configuration-readiness`, `v1-upgrade-readiness`, `products-missing-warehouses`, `unpublished-products`, `products-missing-images`, `option-values-missing-media`) and resolve all errors/warnings.
- [ ] **Run a live smoke test:** Place one low-value real order, verify the payment webhook marks the invoice **Paid**, confirm receipt & email delivery, then issue a refund and check logs for zero warnings/errors.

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

    Production `appsettings.json` recipe and all infrastructure settings sections.

-   :material-credit-card-outline:{ .lg .middle .merch-icon } **[Built-in Payment Providers](../payments/payment-providers.md)**

    ---

    Webhook URLs, required events, and live credential fields for all 17 providers.

-   :material-heart-pulse:{ .lg .middle .merch-icon--emerald } **[Health Checks](../health-checks/health-checks.md)**

    ---

    Built-in store diagnostics and writing custom `IHealthCheck` checks.

-   :material-clock-check-outline:{ .lg .middle .merch-icon } **[Background Jobs](../background-jobs/background-jobs.md)**

    ---

    Schedules and monitoring for all 24 hosted background workers.

</div>
