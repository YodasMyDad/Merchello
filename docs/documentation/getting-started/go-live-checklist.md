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
- [ ] **Lock `StoreCurrencyCode`:** Confirm your ISO 4217 base currency in **Merchello → Store Settings → General & Policies → Store & Currency** — it locks permanently once the first invoice exists.
- [ ] **Set `WebsiteUrl`:** Configure your canonical `https://` URL under **Store Settings → General & Policies → Store & Currency** (used for email links/logos, digital downloads, payment return URLs, and UCP discovery).
- [ ] **Complete identity, policies & display flags:** Fill Store Name, Email, Phone, Address, Logo, Terms/Privacy URLs & modal content (**Store Settings → General & Policies → Policies & Legal**), and verify `DisplayPricesIncTax`, `PricesIncludeTax`, `ShowStockLevels`, `LowStockThreshold`, and Back-in-Stock Waitlist settings.
- [ ] **Review Guest Checkout Policy & GDPR Double Opt-In:** Under **Store Settings → Checkout → Flow & Recovery**, verify `GuestCheckoutPolicy` (allow guest vs. require account) and `RequireMarketingDoubleOptIn` alongside checkout field toggles (phone, company, order notes, gift options).
- [ ] **Configure Return Policy / RMA & Product Reviews:** Set return windows, auto-approval rules, and return reasons under **Store Settings → Returns & Reviews → Returns & RMA**; configure your active review provider under **Providers → Reviews** (Merchello Native, Reviews.io, Trustpilot, or Feefo) and moderation/verified-buyer rules under **Store Settings → Returns & Reviews → Product Reviews**.
- [ ] **Verify XML Sitemap & 301/302 Redirects:** Confirm product sitemaps and configure 301/302 URL redirects for any migrated legacy product or collection URLs ([Product SEO, Redirects & Sitemap](../products/product-seo.md)).
- [ ] **Multi-store setups only:** Verify every store under **Merchello → Stores** has its production **Domains & Routing** (hostnames / path prefixes / Umbraco site roots), per-store `WebsiteUrl` & currency lock, per-store **User Group** access restrictions, and store-scoped webhook URLs (`/umbraco/merchello/webhooks/payments/{alias}/{storeKey}` and `/fulfilment/{key}/{storeKey}`) for any **Store Override** providers ([Multi-Store Guide](../global-commerce/multi-store.md)).

## 2. Security, Reverse Proxy, Audit Trail & Data Protection

- [ ] **Persist and share ASP.NET Core Data Protection keys:** Configure persistent shared key storage (Azure Blob Storage + Key Vault, Redis, SQL, or mounted volume) for containers, Kubernetes, App Service, or multi-node hosting.

!!! warning "Why persistent Data Protection keys are mandatory in containers & multi-node hosting"
    Merchello encrypts provider credentials, webhook signing secrets/auth headers, Supplier Direct FTP/SFTP passwords, UCP signing keys, and `Merchello.ConfirmationToken` cookies with ASP.NET Core Data Protection. Ephemeral or unshared keys break secret decryption on restart and order confirmation cookies behind load balancers.

- [ ] **Use SQL Server, not SQLite:** On SQLite, sign-ins and saves can hang for minutes when several people are busy at once ([details](../advanced/umbraco-ef-core.md#sql-server-for-a-live-shop)).
- [ ] **SQL Server only: consider `READ_COMMITTED_SNAPSHOT`:** With this database setting, reads don't wait for requests that are saving, which prevents deadlocks between the two. Azure SQL Database has it on already. Merchello never turns it on for you: read [what it costs and how to turn it on](../advanced/umbraco-ef-core.md#read-committed-snapshot).
- [ ] **Configure `Merchello:ReverseProxy` behind load balancers/CDNs:** If running behind Nginx, Cloudflare, Azure Front Door, or container ingress, set `"Merchello:ReverseProxy": { "Enabled": true, "KnownProxies": [...], "KnownNetworks": [...] }` so rate limiting, audit logging, and store resolution observe real client IPs without trusting spoofed `X-Forwarded-For` headers ([Configuration Reference](./configuration-reference.md#merchelloreverseproxy-reverseproxysettings)).
- [ ] **Configure `Merchello:DownloadTokenSecret` (digital products):** Provide a cryptographically random secret (**≥ 32 characters**, e.g. `openssl rand -hex 32`) via environment variables or Key Vault (`DownloadLinkFactory` fails closed otherwise). *(Optional: set `Merchello:OrderStatusTokenSecret` if you prefer an explicit env-var key over the auto-generated database key for guest order-status links.)*
- [ ] **Audit M2M Admin API Keys:** Remove any development keys, rotate staging secrets, and verify every production **M2M Admin API Key** is scoped to the minimum required permissions and stores.
- [ ] **Verify Compliance Audit Trail:** Review `Merchello:AuditTrail` (`RetentionDays` defaults to `2555` / ~7 years for SOX/tax retention, `IncludeIpAddress`/`IncludeUserAgent`, and `SensitiveFields`; see [Compliance Audit Trail](../store-configuration/audit-trail.md)).
- [ ] **Enforce HTTPS & check outbound URLs / webhook circuit breaker:** Outbound clients (webhooks, image imports, UCP) disable auto-redirects and block private/loopback IP ranges; confirm webhook endpoints use final `https://` URLs with no `301`/`302` hops, and review `Merchello:Webhooks:CircuitBreakerFailureThreshold` (default `10` consecutive failures before auto-disabling a dead subscription).
- [ ] **Review Built-In MCP Server:** In **Store Settings → Integrations → AI & MCP**, keep MCP disabled if unused (or set `"Merchello:Mcp:AllowEnable": false`), or verify production `PublicBaseUrl`, revoke dev tunnels/test grants, and restrict **Allow AI Write Proposals**.
- [ ] **Headless / SPA deployments only:** Verify `EnableCheckout` / `EnableProductRendering`, **Website URL**, and either a same-origin proxy **or** explicit CORS (`AllowCredentials()` + `X-Requested-With`/`X-Merchello-Csrf` headers) + `"Merchello:Cookies": { "SameSite": "None" }` + `ConfigureApplicationCookie` over HTTPS ([Headless & SPA Guide](./headless-spa-guide.md)).

## 3. Payments

- [ ] **Disable Test / Sandbox Mode:** Enter live credentials under **Merchello → Configuration → Providers → Payments**. Key prefixes are validated automatically against Test Mode on save for **6 providers**: Stripe (`*_live_` vs `*_test_`), Mollie (`live_` vs `test_`), Nets Easy (`live-*-key-` vs `test-*-key-`), Revolut (`sk_sandbox_` vs live `sk_`), Amazon Pay (`LIVE-` vs `SANDBOX-`), and TrueLayer (`sandbox-` Client ID).
- [ ] **Register production webhooks & signing secrets:** Point active gateways to `https://your-site.com/umbraco/merchello/webhooks/payments/{alias}` (or `/{alias}/{storeKey}` for store overrides) and save live signing secrets ([Built-in Payment Providers](../payments/payment-providers.md)).
- [ ] **Review Purchase Order availability:** Disable **Purchase Order** in checkout under **Providers → Payments → Manual Payment** unless B2B customers should place PO orders online.
- [ ] **Check multi-currency & express wallets:** Map Braintree Merchant Account IDs per currency and verify Apple Pay domains where enabled.

## 4. Shipping, Click & Collect & Tax

- [ ] **Verify warehouse origin addresses & service regions:** Check street, city, postal code, country, and included/excluded regions on every warehouse (or Simple Mode shipping origin).
- [ ] **Verify Click & Collect pickup locations (if enabled):** Confirm pickup addresses, opening hours, and collection instructions under **Logistics → Shipping** (Simple Mode) or **Warehouses** (Advanced Mode).
- [ ] **Check product weights & package dimensions:** Live carriers (FedEx, UPS, DHL Express, EasyPost, Shipmondo) require accurate weights and box dimensions ([Shipping Overview](../shipping/shipping-overview.md)).
- [ ] **Switch carriers & external tax providers to `production`:** Move live carriers and Avalara / Stripe Tax / TaxJar to `production` and run **Test Connection**.
- [ ] **Keep Manual tax rates configured as fallback** ([Tax Overview](../tax/tax-overview.md)) and confirm [Shipping Tax](../tax/shipping-tax.md) mode (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`) matches local tax rules.

## 5. Email, Feeds, Recovery & Reminders

- [ ] **Configure production SMTP / `IEmailSender`:** Set `DefaultFromAddress` and `DefaultFromName` in **Store Settings → Email Branding** and verify SPF/DKIM/DMARC DNS records. Open **Merchello → Configuration → Emails**: a banner tells you when Umbraco has no mail server. Then send a test email.
- [ ] **Send test emails** from **Merchello → Emails** across active topics (order confirmation, shipping, refunds, digital downloads, return updates, review requests, back-in-stock alerts) to an external inbox.
- [ ] **Verify Product Feeds (if enabled):** Confirm live feed URLs, currency/tax settings, and `Merchello:ProductFeeds:AutoRefreshEnabled` across active channels (**Google Shopping**, **OpenAI**, **Meta**, **TikTok**, and **Pinterest**; see [Product Feeds](../product-feeds/product-feeds-overview.md)).
- [ ] **Confirm background schedules:** Review Abandoned Cart delays, Invoice Reminder schedules, and `Merchello:Checkout:UnpaidInvoiceExpirationHours` (`24h` default).

## 6. Backoffice Permissions, Refund Caps & Health Checks

- [ ] **Grant `Merchello.Section`, all 22 granular verbs & Refund Caps to non-Admin groups** under **Users → User Groups** (otherwise `/umbraco/api/v1/*` returns `403 Forbidden`), including `Merchello.Reviews.Read` / `Merchello.Reviews.Write` and appropriate store-currency **Refund Caps** ([Permissions & Roles](../store-configuration/permissions-and-rbac.md)).
- [ ] **Run all 6 Health Checks** under **Merchello → Health Checks** (`store-configuration-readiness`, `v1-upgrade-readiness`, `products-missing-warehouses`, `unpublished-products`, `products-missing-images`, `option-values-missing-media`) and resolve all errors/warnings.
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

    Webhook URLs, required events, and live credential fields for all 18 providers.

-   :material-heart-pulse:{ .lg .middle .merch-icon--emerald } **[Health Checks](../health-checks/health-checks.md)**

    ---

    Built-in store diagnostics and writing custom `IHealthCheck` checks.

-   :material-clock-check-outline:{ .lg .middle .merch-icon } **[Background Jobs](../background-jobs/background-jobs.md)**

    ---

    Schedules and monitoring for all 32 hosted background workers.

</div>
