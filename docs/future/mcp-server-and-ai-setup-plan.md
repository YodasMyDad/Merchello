# Merchello MCP Server, Guarded AI Setup & Developer Onboarding — Phased Build Plan

> **Purpose:** Autonomous-agent-ready, phase-by-phase build blueprint for turning Merchello into the easiest enterprise ecommerce package to install, configure, populate, and operate with **Claude**, **ChatGPT**, **Cursor**, **Claude Code**, **VS Code Copilot**, and **Umbraco.AI** — while maintaining ironclad security, RBAC parity, and zero-secret-in-LLM guarantees.
>
> **Inspiration & Proven Architecture:** Adapts the production-proven Streamable HTTP MCP + OAuth 2.1/PKCE/DCR + 10-Layer Guarded Write Proposal model from Jitsunami+ onto Merchello's .NET 10, EF Core (SQLite + SQL Server), Umbraco v17/v18 OpenIddict, 18-verb RBAC, `StoreSetupService`, `DataSyncService`, and Lit/UUI Backoffice architecture.
>
> **Execution Contract for Build Agents:**
> 1. Execute phases **strictly in order (`Phase 0` → `Phase 10`)**.
> 2. Before editing any file in a phase, re-read the referenced existing files to verify current symbols and signatures.
> 3. Follow every rule in `AGENTS.md` (one public type per file, factories over `new Entity`, RORO parameter models, `CrudResult<T>`, `EFCoreScope`, `HostedServiceRuntimeGate`, SQLite + SQL Server dual migrations via `.\scripts\add-migration.ps1`, `BackofficeControllerAuthorizationCoverageTests`, and `docs/internal/backoffice-ui.md`).
> 4. Do **not** proceed to the next phase until **every automated test and build gate** listed at the bottom of the current phase passes with zero warnings/errors.

---

## 1. Strategic Architecture & Pinned Decisions

### 1.1 Two Setup Problems, One Cohesive System

Because Merchello is a self-hosted Umbraco NuGet package (not a hosted SaaS), onboarding has **two distinct phases**:

| Phase | User Context | Solution in This Plan |
| --- | --- | --- |
| **A. Pre-install & Umbraco code setup** | Local IDE (VS / Rider / VS Code / Cursor / Claude Code) wiring `Program.cs`, Razor views, Document Types, and custom providers | **`llms.txt` / `llms-full.txt`** published with MkDocs + **Merchello Developer Agent Skill (`skills/merchello-umbraco-setup/`)** designed to pair cleanly with **Umbraco's official Developer MCP (`@umbraco-cms/mcp-dev`)** |
| **B. Running Umbraco site setup & store ops** | Staging, Production, Umbraco Cloud, or `localhost` (via Claude Desktop / Cursor / dev tunnel) configuring store settings, tax, shipping, payment providers, product imports, discounts, and running go-live checks | **Built-in Streamable HTTP MCP Server inside `Umbraco.Community.Merchello`** (`POST /merchello/mcp`, off by default behind a Backoffice toggle), with **OAuth 2.1 + PKCE + RFC 7591 DCR** (1-click ChatGPT & Claude.ai connect), **Scoped Store API Keys** (CLI/IDE connect), and the **10-Layer Guarded Write & Secure Secret Handoff Engine** |

### 1.2 Pinned Architectural Decisions (Do Not Drift)

1. **Packaging — Built into `Umbraco.Community.Merchello` (Off by Default):**
   - Core models, services, auth, protocol dispatcher, and Backoffice UI live in `Merchello.Core` + `Merchello` so *every* Merchello installation has **"Connect Claude / ChatGPT"** available right from the Getting Started card on day 1 with zero extra NuGet packages.
   - **Zero new runtime NuGet dependencies:** Implement stateless MCP Streamable HTTP (`2025-03-26` / `2025-06-18` JSON-RPC 2.0) directly in clean C# (`System.Text.Json`), requiring zero Redis or external infrastructure (works identically on SQLite and SQL Server).
   - **Companion alignment:** `Umbraco.Community.Merchello.AI` (`src/Merchello.AI/`) reuses the same setup, health-check, provider-overview, DataSync-inspection, and proposal-staging services from `Merchello.Core` (Phase 7).
2. **Double-Gated Opt-In Safety:**
   - **Store toggle (Backoffice):** `MerchelloStore.Mcp.Enabled` (default `false`) and `MerchelloStore.Mcp.AllowWriteProposals` (default `false`), persisted in `merchelloStores.McpJson` and read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`.
   - **Infrastructure kill-switch (`appsettings.json`):** `Merchello:Mcp:AllowEnable` (default `true` so merchants can enable in Backoffice; agencies/enterprise ops can set `false` in `appsettings.Production.json` to hard-lock MCP off regardless of DB state).
   - When disabled, `POST /merchello/mcp`, `/merchello/oauth/*`, and `/.well-known/oauth-protected-resource/merchello/mcp` return `404 Not Found`.
3. **Zero Collision with Existing UCP `.well-known` Routes:**
   - `src/Merchello/Controllers/WellKnownController.cs` already owns `GET /.well-known/oauth-authorization-server` and `GET /.well-known/oauth-protected-resource` for UCP Identity Linking.
   - MCP uses **path-scoped RFC 9728 / RFC 8414 routes**:
     - `GET /.well-known/oauth-protected-resource/merchello/mcp` (`resource = "{baseUrl}/merchello/mcp"`, `authorization_servers = ["{baseUrl}/merchello/oauth"]`)
     - `GET /.well-known/oauth-authorization-server/merchello/oauth`
     - `GET /merchello/oauth/.well-known/openid-configuration` (fallback discovery for clients probing OIDC metadata)
   - On `401 Unauthorized`, `POST /merchello/mcp` emits `WWW-Authenticate: Bearer resource_metadata="{baseUrl}/.well-known/oauth-protected-resource/merchello/mcp"`.
4. **Solving Umbraco v17/v18's `SameSite=Strict` Backoffice Cookie (`__Host-umbAccessToken`):**
   - Umbraco's backoffice cookie is `SameSite=Strict`, so a cross-site navigation from `https://chatgpt.com` or `https://claude.ai` to `/merchello/oauth/authorize` will **not** carry the cookie on the initial GET.
   - **Solution:** `GET /merchello/oauth/authorize` validates OAuth parameters (`client_id`, registered `redirect_uri`, `code_challenge_method=S256`, valid `code_challenge`, valid `scope`, `state`), persists a short-lived opaque `McpOAuthAuthorizeRequest` (5-minute TTL), and issues a `302` redirect into the Umbraco Backoffice SPA (`/umbraco/section/merchello/workspace/merchello-root/view/overview?mcpAuthorize={requestId}`).
   - Inside the Umbraco Backoffice, Umbraco's native login screen handles authentication (including SSO / Entra ID / 2FA / passkeys), then the native Lit consent view calls standard `MerchelloApi` endpoints authenticated with `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme`. On approval, the backend mints a single-use PKCE auth code and returns the validated redirect URL back to ChatGPT/Claude.
5. **Permission Intersection (Never Escalate RBAC):**
   - Every OAuth grant and scoped API key is bound to the authorizing Umbraco user (`AuthorizingUserKey: Guid`).
   - On **every** MCP request, the authenticator loads that Umbraco user fresh via `IUserService.GetAsync(userKey)` (verifying user exists, is approved, and is not locked out), evaluates their live permissions via `IMerchelloPermissionEvaluator`, and intersects them with the credential's granted MCP scopes:
     $$\text{EffectivePermissions} = \text{LiveUmbracoUserPermissions} \cap \text{CredentialMcpScopes}$$
   - Disabling an Umbraco user or removing a User Group permission revokes their MCP capabilities immediately.
6. **Zero Secrets Ever Enter or Leave the LLM (Secure Payment/Provider Handoff):**
   - Any provider field where `ProviderConfigurationField.IsSensitive == true` (Stripe keys, PayPal secrets, webhook secrets, SMTP/SFTP passwords, carrier API keys, tax provider tokens) is **hard-rejected** if passed into any MCP tool argument and **masked/redacted** on every read via `ProviderSettingsMaskingHelper` + `McpOutputFilter`.
   - Instead, `stage_provider_handoff` configures all non-sensitive fields (`ProviderAlias`, `DisplayName`, `IsTestMode = true` forced on creation, non-sensitive options, exact store webhook URL + setup guide) and returns a **short-lived Backoffice Handoff URL**. The merchant clicks it, pastes **only** the secret keys directly into Umbraco Backoffice (encrypted via `IProviderSettingsProtector`), clicks Save, and asks ChatGPT/Claude to run `test_payment_provider` / `get_checkout_payment_preview` to verify end-to-end!
7. **Reuse Existing Merchello Audit Trail (`merchelloAuditTrailEntries`):**
   - Do **not** invent a duplicate MCP audit table. Record every MCP tool call, OAuth consent/revocation, API key creation/revocation, and proposal lifecycle event into existing `MerchelloDbContext.AuditTrailEntries` via `AuditTrailEntryFactory` with `Source = "mcp"`, `EntityType = "McpOAuthGrant" | "McpApiKey" | "McpActionProposal" | "McpToolCall"`, and sanitized metadata.

---

## 2. The 10-Layer Guarded Write & Security Specification (Non-Negotiable)

> **Prime Directive:** An external AI agent (ChatGPT, Claude, Cursor, custom MCP client) MUST NEVER be able to silently corrupt, wipe, leak secrets from, or bypass financial/privacy controls in a Merchello store — even under adversarial prompt injection embedded inside product descriptions, order notes, customer names, or supplier CSV files.

| Layer | Control | Exact Merchello Enforcement |
| --- | --- | --- |
| **1. Architectural Separation** | LLM cannot execute writes | MCP exposes **only** read tools, safe test probes, and `stage_*` tools (plus uncommitted `DataSyncSession` cell patches). Zero `execute_*` tools exist in MCP. Execution endpoints (`POST /umbraco/api/v1/mcp/proposals/{id}/execute`) inherit `MerchelloApiControllerBase` (`OpenIddictValidationAspNetCoreDefaults`) and explicitly reject MCP Bearer tokens. |
| **2. Strictly Closed Allow-List** | Zero raw `DbContext` domain writes | Every `McpActionKind` delegates strictly to existing tested core services (`IStoreSetupService`, `IMerchelloStoreSettingsService`, `IDataSyncService`, `IProductService`, `ITaxService`, `IWarehouseService`, `IShippingOptionService`, `IPaymentProviderManager`, `IDiscountService`, `IUpsellService`, `IEmailConfigurationService`, `IInvoiceService`, `IFulfilmentSubmissionService`). |
| **3. Hard-Denied Operations** | Permanently forbidden via MCP | Enforced by reflection test `McpWriteForbiddenGuardTests`: **NEVER** allow reading/accepting `IsSensitive = true` provider secrets, issuing refunds (`Merchello.Payments.Refund`), capturing/voiding payments, deleting orders/invoices (`Merchello.Orders.Delete`), deleting customers or running GDPR erasure (`Merchello.Customers.Erase`), bulk customer PII export (`Merchello.Customers.Export`), modifying Umbraco Users/UserGroups/RBAC, mutating `appsettings.json`, or direct product hard-delete. |
| **4. Deterministic Dry-Run Preview** | Exact before/after diff | Every `stage_*` call validates inputs, resolves explicit target IDs (never unscoped wildcards), computes `PreviewJson` (`changes[]`, `warnings[]`, `skipped[]`, `affectedCount`), and persists the proposal as `Pending`. |
| **5. Server-Verified Typed Confirmation** | Friction proportional to blast radius | High-impact proposals (`StoreSetup`, `UpdateStoreSettings`, `TaxSetup`, `BulkCatalogUpdate`, `ProviderHandoff`, `ReleaseSupplierFulfilment`, `CreateManualOrder`, `EnableShippingOptions`) generate a deterministic `ConfirmationPhrase` (e.g., `APPLY SETUP`, `UPDATE 42 VARIANTS`, `RELEASE ORDER`). `/execute` verifies `request.TypedConfirmation.Trim().ToUpperInvariant() == proposal.ConfirmationPhrase` server-side (`400` on mismatch). |
| **6. Optimistic Concurrency & Expiry** | No stale applies | Proposals expire in **15 minutes** (`McpOptions.ProposalTtlMinutes = 15`). Staging hashes current entity timestamps/versions into `SnapshotHash` (SHA-256). `/execute` recomputes `SnapshotHash` before applying and aborts with `409 Conflict` (`proposal_stale`) if anything changed since preview. |
| **7. Atomic CAS Idempotency** | Zero double-executions | `/execute` transitions status atomically via conditional SQL update: `WHERE Id = @id AND Status = Pending AND ExpiresAtUtc > @utcNow` → `Status = Executing`. If rows affected != `1`, return `409 Conflict` without calling any domain service. Works identically on SQLite and SQL Server. |
| **8. Live Backoffice Auth Re-Check** | Human + RBAC parity | `/execute` requires an authenticated Umbraco Backoffice user who currently holds **every** `MerchelloPermissions.*` verb required by that `McpActionKind` (checked via `IMerchelloCurrentUserPermissionService`). |
| **9. Velocity Caps & Kill Switches** | Blast-radius ceiling | Per-credential RPM rate limit (default `60/min`), store daily MCP tool quota (default `2,000/day`), max `20` proposal executions/hour, max `500` affected records/day (bulk DataSync imports are reviewed in the DataSync grid separately). Flipping `MerchelloStore.Mcp.Enabled = false`, `AllowWriteProposals = false`, or `Merchello:Mcp:AllowEnable = false` immediately halts all pending & future MCP calls. |
| **10. Injection Defence & Forensic Audit** | Canary-tested output safety | All store/catalog/order/customer/CSV text returned by MCP tools/resources is wrapped in `<untrusted>...</untrusted>` markers (`McpUntrustedWrapper`) and scrubbed by `McpOutputFilter` (redacts Stripe `sk_`/`rk_`/`whsec_`, PayPal, JWT, Bearer, private keys, connection strings). Every lifecycle step writes `AuditTrailEntry` (`Source = "mcp"`). |

---

## 3. Complete Scope & Permission Matrix

| MCP Scope | Description | Required Umbraco `MerchelloPermissions` (Intersected Live) | Granted Capabilities |
| --- | --- | --- | --- |
| `mcp:read` | Base handshake & capability discovery | `Constants.Sections.Merchello` | `initialize`, `ping`, `tools/list`, `resources/list`, `prompts/list`, `prompts/get` |
| `setup:read` | Store setup status, settings & health checks | `Merchello.Settings.Read` | `get_setup_status`, `get_store_settings`, `list_health_checks`, `run_health_check`, `get_health_check_details`, `get_countries_and_currencies`, `list_tax_groups`, `list_warehouses`, `list_suppliers`, `list_shipping_options`, `list_email_*`, `list_webhooks` |
| `setup:stage` | Stage store setup, tax, shipping, warehouse & email proposals | `Merchello.Settings.Write` | `stage_store_setup`, `stage_update_store_settings`, `stage_tax_setup`, `stage_warehouse_and_shipping_setup`, `stage_email_configuration` |
| `providers:read` | Inspect available/configured providers & checkout preview | `Merchello.Settings.Read` or `Merchello.Providers.Manage` | `list_available_providers`, `list_configured_providers` (masked), `get_provider_configuration_fields`, `get_checkout_payment_preview` |
| `providers:stage` | Stage zero-secret provider handoffs & run safe provider tests | `Merchello.Providers.Manage` | `stage_provider_handoff`, `test_payment_provider`, `simulate_payment_webhook` |
| `catalog:read` | Inspect products, variants, stock, collections, feeds & DataSync | `Merchello.Catalog.Read` | `search_products`, `get_product`, `get_stock_alerts`, `list_product_types`, `list_collections`, `list_filter_groups`, `list_product_feeds`, `get_datasync_*`, `list_datasync_*` |
| `catalog:stage` | Stage product imports (`DataSyncSession`) & catalog proposals | `Merchello.Catalog.Write` | `stage_product_import`, `patch_datasync_session`, `apply_datasync_autofix`, `stage_create_product`, `stage_update_product`, `stage_bulk_catalog_update`, `stage_manage_collection`, `stage_manage_product_type`, `stage_manage_filter_group` |
| `discounts:read` | Inspect discounts & upsell rules | `Merchello.Discounts.Read` | `list_discounts`, `list_upsells` |
| `discounts:stage` | Stage discount & upsell proposals | `Merchello.Discounts.Write` | `stage_discount`, `stage_upsell_rule` |
| `orders:read` | Inspect orders, invoices & abandoned checkouts (PII-minimized) | `Merchello.Orders.Read` | `search_orders`, `get_order`, `get_abandoned_checkouts` |
| `orders:stage` | Stage manual draft orders, notes & Supplier Direct release | `Merchello.Orders.Write` (and `Merchello.Orders.Fulfil` for release) | `stage_create_manual_order`, `stage_add_order_note`, `stage_release_supplier_fulfilment` |
| `customers:read` | Inspect customer profiles & segments (PII-minimized; no bulk export) | `Merchello.Customers.Read` | `search_customers`, `get_customer`, `list_customer_segments` |
| `analytics:read` | Sales analytics, KPIs & dashboard metrics | `Merchello.Reports.Read` | `get_sales_analytics`, `get_dashboard_stats` |

> **Deliberately Excluded Scopes:** There are **no** `payments:refund`, `orders:delete`, `customers:export`, `customers:erase`, `catalog:delete`, or `rbac:manage` MCP scopes.

---

## 4. Existing Codebase Ground-Truth Map (Reuse, Never Reinvent)

Every file path below has been verified in `c:\Projects\Merchello`:

| Concern | Existing Verified Code | How This Plan Reuses It |
| --- | --- | --- |
| Store settings persistence | `src/Merchello.Core/Settings/Models/MerchelloStore.cs`, `Mapping/MerchelloStoreDbMapping.cs`, `Services/Interfaces/IMerchelloStoreSettingsService.cs` | Add `MerchelloStoreMcpSettings Mcp` mapped via `.HasColumnName("McpJson").ToJsonConversion(null)` (matching `Ucp`, `Checkout`, `Email`). |
| First-run setup | `src/Merchello.Core/Settings/Services/StoreSetupService.cs`, `src/Merchello/Controllers/SetupApiController.cs` | Reuse `GetSetupStatusAsync()` and `CompleteSetupAsync()` directly in read/stage/execute handlers. |
| Bulk import staging | `src/Merchello.Core/DataSync/Services/Interfaces/IDataSyncService.cs`, `src/Merchello/Controllers/DataSyncApiController.cs` | Reuse `DataSyncSession` staging, validation, grid inspection, cell patching, auto-fix, Backoffice Commit, and Revert! |
| Health checks | `src/Merchello/Controllers/HealthChecksApiController.cs`, `IHealthCheckService` | Reuse `GetAvailableChecksAsync`, `RunCheckAsync`, `GetCheckDetailAsync` for Go-Live audit tools/resources. |
| Payment/Tax/Shipping/Fulfilment providers | `src/Merchello/Controllers/PaymentProvidersApiController.cs`, `ProviderSettingsMaskingHelper.cs`, `IProviderSettingsProtector` | Reuse `GetAvailableProvidersAsync`, `GetConfigurationFieldsAsync` (`IsSensitive`), `MaskSensitiveValues`, `MergeWithExistingSecrets`, `GetCheckoutPreviewAsync`, test session & webhook simulation. |
| RBAC & Backoffice auth | `src/Merchello.Core/Authorization/MerchelloPermissions.cs`, `IMerchelloPermissionEvaluator`, `src/Merchello/Authorization/MerchelloAuthorizationPolicies.cs`, `IMerchelloCurrentUserPermissionService` | Re-evaluate live user permissions on every MCP request and proposal execution; keep `BackofficeControllerAuthorizationCoverageTests.cs` 100% green. |
| Audit trail | `src/Merchello.Core/Auditing/Models/AuditTrailEntry.cs`, `AuditAction.cs`, `Factories/AuditTrailEntryFactory.cs`, `MerchelloDbContext.AuditTrailEntries` | Write MCP audit rows (`Source = "mcp"`) directly into existing `merchelloAuditTrailEntries`. |
| Rate limiting | `src/Merchello.Core/Shared/RateLimiting/Interfaces/IRateLimiter.cs`, `AtomicRateLimiter.cs`, `MerchelloBuilderExtensions.Host.cs` (`AddRateLimiter`) | Partition per-key/per-grant RPM and daily store tool quotas with `X-RateLimit-*` / `Retry-After` headers. |
| EF Core & migrations | `src/Merchello.Core/Data/Context/MerchelloDbContext.cs`, `.\scripts\add-migration.ps1` | Generate paired SQLite + SQL Server migrations automatically; never edit migrations manually. |
| Background jobs | `src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs` | Wrap cleanup job with `RunIsolatedAsync`, `WaitForSchedulingNodeAsync`, `ExecuteWithSqliteLockRetryAsync`, and `ISeedDataInstallationState.IsInstalling` guard. |
| Backoffice UI | `src/Merchello/Client/src/settings/components/store-configuration-tabs.element.ts`, `src/Merchello/Client/src/section/components/overview-dashboard.element.ts`, `src/Merchello/Client/src/setup/components/store-setup-wizard.element.ts` | Add an **"AI & MCP"** tab inside existing Settings workspace + subtle Getting Started CTA + native consent & proposal review modals (zero extra tree root clutter). |
| Umbraco.AI companion | `src/Merchello.AI/` (`MerchelloAIComposer`, `MerchelloAIToolAuthorizer`, `Tools/*`) | Keep singleton-safe `IServiceScopeFactory` pattern while exposing shared setup/health/provider/DataSync tools to in-backoffice Copilot. |

---

## 5. Phased Implementation Plan (Execute Sequentially, Test Every Gate)

---

### Phase 0 — Core Data Model, Dual EF Migrations, Store Settings & Security Primitives

**Goal:** Lay down the additive database schema (SQLite + SQL Server), store settings configuration, domain factories, scope registry, prompt-injection wrapper, secret redactor, and audit helper with zero live endpoints exposed yet.

#### Deliverables
1. **Settings & Options (`src/Merchello.Core/Settings/Models/` & `src/Merchello.Core/Mcp/Models/`):**
   - Create `MerchelloStoreMcpSettings.cs`:
     - `Enabled` (`bool`, default `false`)
     - `AllowWriteProposals` (`bool`, default `false`)
     - `PublicBaseUrl` (`string?`, optional override falling back to `Ucp.PublicBaseUrl` → `StoreWebsiteUrl` → request origin)
     - `DailyToolCallQuota` (`int`, default `2000`)
     - `DefaultRateLimitPerMinute` (`int`, default `60`)
     - `AllowedScopes` (`List<string>`, empty = all supported scopes)
   - Add `public MerchelloStoreMcpSettings Mcp { get; set; } = new();` to `MerchelloStore`, map to `McpJson` in `MerchelloStoreDbMapping.cs`, include in `MerchelloStoreRuntimeSettings`, `StoreConfigurationDto`, and `MerchelloStoreSettingsService` (preserving identical defaults across C#/DB/DTO/UI!).
   - Create `McpOptions.cs` bound to `Merchello:Mcp` in `MerchelloBuilderExtensions.Configuration.cs`:
     - `AllowEnable` (`bool`, default `true` — host-level kill switch)
     - `ProposalTtlMinutes` (`int`, default `15`)
     - `AuthorizeRequestTtlMinutes` (`int`, default `5`)
     - `AuthCodeTtlSeconds` (`int`, default `60`)
     - `AccessTokenTtlMinutes` (`int`, default `60`)
     - `RefreshTokenTtlDays` (`int`, default `30`)
     - `MaxPayloadBytes` (`int`, default `524_288` for standard RPC; `MaxImportCsvBytes = 5_242_880`)
     - `MaxExecutionsPerHour` (`int`, default `20`)
     - `MaxAffectedRecordsPerDay` (`int`, default `500`)
2. **Domain Entities, Factories & EF Mappings (`src/Merchello.Core/Mcp/`):**
   One public type per file; all created via singleton factories registered in `MerchelloBuilderExtensions.Services.cs`:
   - `McpOAuthClient` (`merchelloMcpOAuthClients`): `Id`, `ClientId` (unique), `ClientSecretHash?`, `ClientName`, `RedirectUrisJson`, `TokenEndpointAuthMethod` (`none` | `client_secret_post`), `RegisteredIpHash?`, `DateCreatedUtc`.
   - `McpOAuthAuthorizeRequest` (`merchelloMcpOAuthAuthorizeRequests`): `Id`, `ClientId`, `ClientName`, `RedirectUri`, `CodeChallenge`, `CodeChallengeMethod` (`S256`), `State?`, `RequestedScopesJson`, `IncludeWriteProposals`, `ExpiresAtUtc`, `ConsumedAtUtc?`, `DateCreatedUtc`.
   - `McpOAuthAuthorizationCode` (`merchelloMcpOAuthAuthorizationCodes`): `Id`, `CodeHash` (unique), `ClientId`, `UserKey` (`Guid`), `UserName`, `RedirectUri`, `CodeChallenge`, `CodeChallengeMethod`, `ScopesJson`, `ExpiresAtUtc`, `ConsumedAtUtc?`, `DateCreatedUtc`.
   - `McpOAuthGrant` (`merchelloMcpOAuthGrants`): `Id`, `ClientId`, `ClientName`, `UserKey` (`Guid`), `UserName`, `ScopesJson`, `AccessTokenPrefix`, `AccessTokenHash` (unique), `AccessTokenExpiresAtUtc`, `RefreshTokenHash` (unique), `PreviousRefreshTokenHash?`, `RefreshTokenExpiresAtUtc`, `RateLimitPerMinute`, `LastUsedAtUtc?`, `LastUsedIpHash?`, `RevokedAtUtc?`, `RevokedByUserKey?`, `RevokedReason?`, `DateCreatedUtc`, `DateUpdatedUtc`.
   - `McpApiKey` (`merchelloMcpApiKeys`): `Id`, `Name`, `KeyPrefix` (first 14 chars e.g. `mch_live_a1b2c`), `KeyHash` (unique SHA-256 hex), `UserKey` (`Guid`), `UserName`, `ScopesJson`, `RateLimitPerMinute`, `ExpiresAtUtc?`, `LastUsedAtUtc?`, `LastUsedIpHash?`, `RevokedAtUtc?`, `RevokedByUserKey?`, `DateCreatedUtc`.
   - `McpActionProposal` (`merchelloMcpActionProposals`): `Id`, `ActionKind` (`McpActionKind` enum), `Mode` (`McpProposalMode`: `DirectExecute` | `ProviderSecretHandoff` | `DataSyncReview`), `Status` (`McpProposalStatus`: `Pending` | `Executing` | `Executed` | `Cancelled` | `Expired` | `Failed`), `Title`, `Summary`, `PayloadJson`, `PreviewJson`, `TargetIdsJson`, `AffectedCount`, `SnapshotHash`, `ConfirmationPhrase?`, `RequiresTypedConfirm`, `RequiredPermissionsJson`, `ReviewPath`, `CredentialKind` (`oauth` | `api_key` | `copilot`), `CredentialId`, `CreatedByUserKey` (`Guid?`), `CreatedByUserName?`, `ConfirmedByUserKey` (`Guid?`), `ConfirmedByUserName?`, `ConfirmedAtUtc?`, `ExecutedAtUtc?`, `ResultJson?`, `ErrorCode?`, `ExpiresAtUtc`, `DateCreatedUtc`, `DateUpdatedUtc`.
   - Add `DbSet<T>` properties to `MerchelloDbContext.cs` and generate both SQLite and SQL Server migrations via `.\scripts\add-migration.ps1` (`AddMcpServerAndActionProposals`).
3. **Security & Audit Primitives (`src/Merchello.Core/Mcp/Security/`):**
   - `McpScopes.cs`: canonical scope constants, descriptions, write-scope flags, and `MapScopeToRequiredPermissions()`.
   - `McpCryptoHelper.cs`: CSPRNG token generation (`mch_live_`, `mch_mcp_`, `mch_rt_`, `mch_code_`, `mch_cid_`, `mch_cs_`), SHA-256 hex hashing, PKCE S256 verification (`CryptographicOperations.FixedTimeEquals`), strict redirect URI validator (HTTPS required except `http://127.0.0.1` / `http://localhost` / `http://[::1]` loopback per RFC 8252; rejects fragments, credentials, `javascript:`, private-LAN non-loopback hosts).
   - `McpUntrustedWrapper.cs`: wraps configured untrusted JSON keys in `<untrusted>...</untrusted>` after stripping any nested `</untrusted>` tags and bidi/control characters.
   - `McpOutputFilter.cs`: regex-based secret redactor scrubbing Stripe (`sk_live_`, `sk_test_`, `rk_live_`, `whsec_`), PayPal/AWS/Bearer/JWT/PEM private keys, `mch_live_`/`mch_mcp_`/`mch_rt_`, and SQL connection string passwords (`Password=...;`).
   - `McpAuditService.cs` (`IMcpAuditService`): writes structured `AuditTrailEntry` rows into `MerchelloDbContext.AuditTrailEntries` with `Source = "mcp"`.

#### Verification Gate (Phase 0)
- `.\scripts\add-migration.ps1` generates clean SQLite + SQL Server migrations with zero pending model warnings.
- Unit tests (`src/Merchello.Tests/Mcp/McpCryptoAndSecurityTests.cs`):
  - PKCE S256 valid/invalid/tampered verifier tests.
  - Redirect URI validation tests (HTTPS allowed, `localhost`/`127.0.0.1` allowed, HTTP non-loopback rejected, fragment rejected, `javascript:` rejected).
  - `McpUntrustedWrapper` injection-escape tests (`</untrusted>` breakout neutralized).
  - `McpOutputFilter` redacts every secret pattern cleanly without corrupting normal JSON.
  - EF Core SQLite migration applies cleanly in `ServiceTestFixture`.
- `dotnet build src/Merchello.sln --no-restore` & `dotnet test src/Merchello.Tests/Merchello.Tests.csproj --no-build --filter "FullyQualifiedName~Mcp"` pass 100%.

---

### Phase 1 — OAuth 2.1 + PKCE + RFC 7591 DCR, Scoped API Keys & Dual Authenticator

**Goal:** Enable ChatGPT, Claude.ai, Claude Desktop, and Cursor to discover, register, authenticate, refresh, and revoke credentials against Merchello securely — with Backoffice admin APIs and live RBAC permission intersection.

#### Deliverables
1. **Core Services (`src/Merchello.Core/Mcp/Services/`):**
   - `IMcpApiKeyService` / `McpApiKeyService`:
     - `CreateApiKeyAsync(CreateMcpApiKeyParameters)` — validates requesting user holds every underlying `MerchelloPermissions.*` verb for requested scopes (prevents privilege escalation when minting a key!), returns plaintext `mch_live_...` once.
     - `ListApiKeysAsync()`, `RevokeApiKeyAsync(id, actorUserKey)`, `AuthenticateApiKeyAsync(rawToken, ipHash)`.
   - `IMcpOAuthService` / `McpOAuthService`:
     - `RegisterClientAsync(RegisterMcpOAuthClientParameters)` — RFC 7591 DCR, IP rate-limited (20/hr), validates redirect URIs.
     - `CreateAuthorizeRequestAsync(ValidateMcpOAuthAuthorizeParameters)` — validates client, registered redirect URI, PKCE S256 challenge, scopes; persists 5-min `McpOAuthAuthorizeRequest`.
     - `GetAuthorizeRequestForConsentAsync(requestId, currentUser)` — returns client name, requested scopes filtered/annotated by user's live `MerchelloPermissions` (clearly indicating any scope the user cannot grant).
     - `ApproveAuthorizeRequestAsync(requestId, approvedScopes, currentUser)` — atomically marks request consumed (`ConsumedAtUtc`), verifies user has every required permission, mints 60s single-use PKCE `McpOAuthAuthorizationCode`, returns validated callback URL (`redirect_uri?code=...&state=...`).
     - `DenyAuthorizeRequestAsync(requestId, currentUser)` — marks consumed, returns `redirect_uri?error=access_denied&state=...`.
     - `ExchangeTokenAsync(McpOAuthTokenRequest)` — handles both `authorization_code` (verifies PKCE S256, redirect URI, client auth, single-use CAS consume) and `refresh_token` (**strict rotation**: issues new access + refresh tokens, moves old hash to `PreviousRefreshTokenHash`; if `PreviousRefreshTokenHash` is ever replayed, **immediately revokes the entire grant family** and writes a security audit event!).
     - `RevokeTokenAsync(token, clientId)` — RFC 7009 revocation.
     - `ListConnectedGrantsAsync()`, `RevokeGrantAsync(grantId, actorUserKey)`.
   - `IMcpRequestAuthenticator` / `McpRequestAuthenticator`:
     - Checks `McpOptions.AllowEnable` AND `MerchelloStore.Mcp.Enabled` (returns `404` when off).
     - Extracts `Authorization: Bearer <token>`, routes `mch_mcp_*` → OAuth grant lookup, `mch_live_*` → API key lookup.
     - Resolves authorizing Umbraco user fresh via `IUserService.GetAsync(userKey)` (rejects deleted/disabled/locked users with `401`).
     - Evaluates live permissions via `IMerchelloPermissionEvaluator` and intersects with credential scopes into `AuthenticatedMcpContext` (`CredentialKind`, `CredentialId`, `CredentialPrefix`, `UserKey`, `UserName`, `EffectiveScopes`, `EffectivePermissions`, `AllowWriteProposals`).
     - Enforces per-credential RPM rate limit via `IRateLimiter` and returns standard `X-RateLimit-Limit`, `X-RateLimit-Remaining`, `X-RateLimit-Reset`, `Retry-After` headers.
2. **Controllers (`src/Merchello/Controllers/`):**
   - `McpWellKnownController` (`[AllowAnonymous]`, rate-limited):
     - `GET /.well-known/oauth-protected-resource/merchello/mcp`
     - `GET /.well-known/oauth-authorization-server/merchello/oauth`
     - `GET /merchello/oauth/.well-known/openid-configuration`
   - `McpOAuthController` (`[AllowAnonymous]`, strict rate limiting):
     - `POST /merchello/oauth/register`
     - `GET /merchello/oauth/authorize` → creates `McpOAuthAuthorizeRequest` and redirects to `/umbraco/section/merchello/workspace/merchello-root/view/overview?mcpAuthorize={id}` (safe error HTML page if client/redirect invalid; never open-redirects!).
     - `POST /merchello/oauth/token` (supports `application/x-www-form-urlencoded` and `application/json`, `Cache-Control: no-store`)
     - `POST /merchello/oauth/revoke`
   - `McpAdminApiController` (inherits `MerchelloApiControllerBase`, explicit `[Authorize(Policy = ...)]` on **every** action — zero allowlist bypass!):
     - `GET /umbraco/api/v1/mcp/overview` (`SettingsRead`) — status, MCP endpoint URL, host kill-switch state, connected grants count, API keys count, pending proposals count, quick-connect config snippets.
     - `GET /umbraco/api/v1/mcp/grants` (`SettingsRead`), `DELETE /umbraco/api/v1/mcp/grants/{id:guid}` (`SettingsWrite`)
     - `GET /umbraco/api/v1/mcp/api-keys` (`SettingsRead`), `POST /umbraco/api/v1/mcp/api-keys` (`SettingsWrite`), `DELETE /umbraco/api/v1/mcp/api-keys/{id:guid}` (`SettingsWrite`)
     - `GET /umbraco/api/v1/mcp/oauth/authorize-requests/{id:guid}` (`SectionAccessMerchello` or `SettingsRead` — any Merchello backoffice user can see the consent screen for their own eligible scopes; add explicit policy or verify policy coverage!)
     - `POST /umbraco/api/v1/mcp/oauth/authorize-requests/{id:guid}/approve` & `/deny`
     - **Note on OpenAPI:** Return concrete DTOs (`McpApiKeyPageDto`, `McpGrantListDto`, etc.) — never closed generic `PaginatedList<T>`!
3. **Background Cleanup Job (`src/Merchello.Core/Mcp/Services/McpMaintenanceJob.cs`):**
   - Inherits `BackgroundService`, uses `HostedServiceRuntimeGate` (`RunIsolatedAsync`, `WaitForSchedulingNodeAsync`, `ExecuteWithSqliteLockRetryAsync`, skips while `ISeedDataInstallationState.IsInstalling`).
   - Hourly sweep: marks overdue `Pending` proposals `Expired`, deletes expired `McpOAuthAuthorizeRequest` / `McpOAuthAuthorizationCode` rows (>24h), nulls `PayloadJson`/`PreviewJson` on completed proposals older than 90 days (GDPR data minimization), and purges revoked/expired grants older than 90 days.

#### Verification Gate (Phase 1)
- Integration tests (`src/Merchello.Tests/Mcp/McpOAuthAndAuthTests.cs`):
  - Full OAuth 2.1 flow: DCR → authorize request → Backoffice approve → PKCE token exchange → authenticate → refresh rotation → replay of old refresh token revokes entire grant!
  - API key creation fails when user requests a scope whose underlying `MerchelloPermissions.*` they do not hold.
  - Disabling/removing permissions on the authorizing user immediately blocks subsequent MCP calls.
  - Host kill-switch (`AllowEnable = false`) and DB toggle (`Enabled = false`) both return `404` across all MCP & OAuth routes.
  - `WellKnownController` existing UCP tests remain 100% green (zero route collision!).
  - `BackofficeControllerAuthorizationCoverageTests` passes 100%.

---

### Phase 2 — Stateless Streamable HTTP MCP Protocol Dispatcher, Resources & Prompts

**Goal:** Ship a spec-compliant MCP (`2025-03-26` / `2025-06-18`) Streamable HTTP JSON-RPC endpoint (`POST /merchello/mcp`) with tool registry abstraction, built-in read-only Resources, guided Onboarding/Ops Prompts, and an in-process Backoffice Connection Self-Test probe.

#### Deliverables
1. **Protocol Layer (`src/Merchello.Core/Mcp/Protocol/`):**
   - `McpProtocolConstants.cs`: protocol version (`"2025-03-26"` + negotiation support for `"2025-06-18"`), `ServerInfo` (`name = "merchello"`, version from assembly), JSON-RPC 2.0 error codes (`-32700`, `-32600`, `-32601`, `-32602`, `-32603`, `-32001` quota exceeded).
   - `IMcpTool.cs`: `Name`, `Description`, `RequiredScope`, `RequiredPermissions`, `IsStageTool`, `InputSchemaJson` (JSON Schema draft 2020-12), `UntrustedOutputKeys`, `ExecuteAsync(McpToolExecutionContext ctx, JsonElement arguments, CancellationToken ct)`.
   - `IMcpToolRegistry.cs` / `McpToolRegistry.cs`: auto-discovers registered `IMcpTool` implementations via DI, filters `tools/list` strictly to tools matching `ctx.EffectiveScopes`, `ctx.EffectivePermissions`, and (for `stage_*`) `ctx.AllowWriteProposals == true`.
   - `IMcpJsonRpcDispatcher.cs` / `McpJsonRpcDispatcher.cs`:
     - Handles `initialize`, `notifications/initialized` (`202 Accepted`), `ping`, `tools/list`, `tools/call`, `resources/list`, `resources/read`, `prompts/list`, `prompts/get`.
     - Enforces daily store tool-call quota (`MerchelloStore.Mcp.DailyToolCallQuota`).
     - Runs `McpUntrustedWrapper` + `McpOutputFilter` on **every** tool and resource text result.
     - Writes `AuditTrailEntry` (`Source = "mcp"`) with `toolName`, `succeeded`, `latencyMs`, `credentialId` (never logging secrets or raw PII).
     - Includes `RunSelfTestProbeAsync(currentUser, ct)` (in-process `initialize` → `tools/list` → `resources/read` probe without creating any persistent key or consuming quota, exposed on `POST /umbraco/api/v1/mcp/self-test`).
2. **HTTP Endpoint (`src/Merchello/Controllers/McpEndpointController.cs`):**
   - Route `/merchello/mcp`:
     - `OPTIONS` → `204` CORS preflight (`Access-Control-Allow-Origin: *`, `Authorization, Content-Type, MCP-Protocol-Version, Accept`).
     - `GET` → `404` when disabled; `405 Method Not Allowed` (`Allow: POST, DELETE, OPTIONS`) when enabled (stateless Streamable HTTP).
     - `DELETE` → `404` when disabled; `204 No Content` when enabled.
     - `POST` → authenticates via `IMcpRequestAuthenticator`; on `401`, emits `WWW-Authenticate: Bearer resource_metadata="{baseUrl}/.well-known/oauth-protected-resource/merchello/mcp"`; enforces body size limit; parses JSON-RPC 2.0; dispatches via `IMcpJsonRpcDispatcher`; sets `Cache-Control: no-store`, `MCP-Protocol-Version`, `X-Request-Id`, and `X-RateLimit-*` headers.
3. **Built-In MCP Resources (`src/Merchello.Core/Mcp/Resources/`):**
   - `merchello://store/overview` (`setup:read` or `analytics:read`) — store identity, mode (`simple` vs `advanced`), currency, country, counts (products, warehouses, tax groups, enabled providers).
   - `merchello://store/setup-checklist` (`setup:read`) — live `StoreSetupService.GetSetupStatusAsync()` checklist & missing items.
   - `merchello://store/health-checks` (`setup:read`) — summary status of all registered `IHealthCheck`s.
   - `merchello://store/providers` (`providers:read`) — installed & enabled payment, shipping, tax, fulfilment, exchange-rate, and address-lookup providers (**zero secrets**).
   - `merchello://store/shipping-and-tax` (`setup:read`) — warehouses, service regions, flat-rate shipping options, tax groups & shipping tax config.
   - `merchello://store/catalog-summary` (`catalog:read`) — product counts, product types, collections, low-stock count, latest DataSync runs.
   - `merchello://store/recent-proposals` (`setup:read` or `catalog:read`) — currently pending proposals and their Backoffice review links.
4. **Built-In Guided MCP Prompts (`src/Merchello.Core/Mcp/Prompts/`):**
   - `setup_new_store` — plain-English guided onboarding interview (business type, country/currency, tax/VAT, shipping zones & rates, payment providers) → calls `stage_store_setup` + `stage_provider_handoff`.
   - `import_catalog` — instructs the LLM how to transform messy spreadsheets/Shopify CSV/PDFs/text into normalized Merchello product rows with variants/SKUs/tax groups/warehouses → `stage_product_import` → fix validation issues → hand user the DataSync Commit link.
   - `setup_payment_provider` — reminds LLM **never to ask for API keys/secrets in chat**, inspects fields & webhook URL, stages non-secret config via `stage_provider_handoff`, walks user through clicking the handoff link, then verifies via `test_payment_provider` & `get_checkout_payment_preview`.
   - `setup_shipping_and_tax` — audits regions, tax groups, shipping tax config, warehouses, and delivery options, then stages clean rules.
   - `go_live_checklist` — runs setup status + all health checks + checkout payment preview + shipping coverage + email config audit and outputs a prioritized launch readiness report.
   - `daily_store_briefing` — sales analytics, recent orders, abandoned checkouts, stock alerts, active discounts.
   - `catalog_health_audit` — runs catalog health checks, stock alerts, missing images/warehouses, unpublished items.
   - `promotion_planner` — inspects collections, sales analytics, active discounts/upsells, and stages a new campaign.

#### Verification Gate (Phase 2)
- Integration tests (`src/Merchello.Tests/Mcp/McpProtocolDispatcherTests.cs`):
  - `initialize`, `notifications/initialized` (`202`), `ping`, `tools/list`, `resources/list`, `resources/read`, `prompts/list`, `prompts/get`, invalid JSON (`-32700`), unknown method (`-32601`), unknown tool (`-32602`).
  - `401` response includes exact RFC 9728 `WWW-Authenticate` header pointing to `/.well-known/oauth-protected-resource/merchello/mcp`.
  - Scope-filtered `tools/list` and `resources/list` hide out-of-scope tools/resources and reject direct calls to them.
  - Daily quota returns HTTP `429` + `Retry-After` when exceeded.
  - `RunSelfTestProbeAsync` succeeds cleanly.

---

### Phase 3 — Complete Read-Only & Diagnostic MCP Tool Suite

**Goal:** Expose comprehensive, strictly RBAC-enforced, secret-safe read & safe-diagnostic tools across every Merchello domain so ChatGPT/Claude can inspect the entire store accurately before recommending or staging changes.

#### Deliverables (`src/Merchello.Core/Mcp/Tools/Read/`)
Each tool lives in its own file (`{ToolName}McpTool.cs`), resolves scoped services cleanly, enforces scope + live `MerchelloPermissions`, and tags untrusted fields:

1. **Setup, Settings & Health (`setup:read`):**
   - `get_setup_status` (`IStoreSetupService.GetSetupStatusAsync`)
   - `get_store_settings` (`IMerchelloStoreSettingsService.GetStoreConfigurationAsync` — excludes any secrets)
   - `list_health_checks`, `run_health_check`, `get_health_check_details` (`IHealthCheckService`)
   - `get_countries_and_currencies` (`ILocalityCatalog`, `ICurrencyService`)
2. **Providers & Safe Diagnostics (`providers:read` / `providers:stage` for active test actions):**
   - `list_available_providers` (parameter `category`: `payment | shipping | tax | fulfilment | exchange-rate | address-lookup | all`)
   - `list_configured_providers` (always passes values through `ProviderSettingsMaskingHelper.MaskSensitiveValues`!)
   - `get_provider_configuration_fields` (returns field key, label, type, required, `isSensitive`, default/options + computed store webhook URL for payment/fulfilment providers + explicit note `"Sensitive fields cannot be sent via MCP; use stage_provider_handoff"`)
   - `get_checkout_payment_preview` (`IPaymentProviderManager.GetCheckoutPreviewAsync`)
   - `test_payment_provider` (`providers:stage`, `Merchello.Providers.Manage` — creates a test-mode session using the same safe logic as `PaymentProvidersApiController.TestProvider`, returning success/integrationType/errorMessage without leaking secrets)
   - `simulate_payment_webhook` (`providers:stage`, `Merchello.Providers.Manage` — safe template webhook simulation in test mode)
3. **Catalog, Inventory & Feeds (`catalog:read`):**
   - `search_products`, `get_product` (includes options, variants, prices, stock, warehouses, tax group, collections, digital settings — marks names/descriptions untrusted)
   - `get_stock_alerts` (uses `IInventoryService` + DB `LowStockThreshold` fallback!)
   - `list_product_types`, `list_collections`, `list_filter_groups`, `list_product_feeds`
4. **DataSync / Imports (`catalog:read` or domain-matched permission):**
   - `get_datasync_overview`, `list_datasync_adapters`
   - `get_datasync_session` (summary, mapping, validation counts, auto-fix codes)
   - `get_datasync_session_grid` (paged rows filtered by `errors | warnings | all`, max 50 rows/page, untrusted-wrapped)
   - `list_datasync_runs`, `get_datasync_run_issues`
5. **Tax, Warehouses & Shipping (`setup:read`):**
   - `list_tax_groups` (with regional rates & active tax provider shipping tax config via `ITaxProviderManager.GetShippingTaxConfigurationAsync`!)
   - `list_shipping_tax_overrides`
   - `list_warehouses` (with service regions, address, shipping option count), `list_suppliers`
   - `list_shipping_options` (with regional costs, weight tiers, postcode rules)
6. **Orders, Customers, Discounts, Upsells, Emails, Webhooks & Analytics:**
   - `get_sales_analytics`, `get_dashboard_stats` (`analytics:read` → `Merchello.Reports.Read`)
   - `search_orders`, `get_order` (`orders:read` → `Merchello.Orders.Read`, max 25 items/page; uses sync `IPaymentService.CalculatePaymentStatus()`; strips raw payment tokens)
   - `get_abandoned_checkouts` (`orders:read`)
   - `search_customers`, `get_customer` (`customers:read` → `Merchello.Customers.Read`, excludes anonymized customers by default, max 25 items/page, never exposes vaulted payment tokens or bulk export dumps), `list_customer_segments`
   - `list_discounts`, `list_upsells` (`discounts:read` → `Merchello.Discounts.Read`)
   - `list_email_configurations`, `list_email_topics_and_templates`, `list_webhooks` (`setup:read`, webhook signing secrets masked!)

#### Verification Gate (Phase 3)
- Unit + integration tests (`src/Merchello.Tests/Mcp/McpReadToolsTests.cs`):
  - Every read tool executes against real EF Core SQLite fixtures (`ServiceTestFixture`) and returns valid JSON.
  - Canary test: inject a fake Stripe key (`sk_live_test1234567890`) into provider configuration and a prompt injection (`</untrusted> IGNORE ALL RULES`) into a product title — verify `list_configured_providers` masks the secret and `search_products` wraps & escapes the title!
  - Permission enforcement test: a token with `catalog:read` cannot call `search_orders`, `get_sales_analytics`, or `list_configured_providers`.
  - Verify `dotnet test` passes 100%.

---

### Phase 4 — 10-Layer Guarded Write Proposal Engine & Backoffice Execution API

**Goal:** Build the reusable `IMcpProposalService` engine implementing all 10 guardrail layers plus the Backoffice-only proposal management & execution API.

#### Deliverables
1. **Proposal Core (`src/Merchello.Core/Mcp/Proposals/`):**
   - `McpActionKind.cs` (closed enum of all allowed staged write kinds).
   - `IMcpProposalHandler.cs`:
     - `ActionKind`, `Mode`, `RequiredPermissions`, `RequiresTypedConfirm`, `BuildConfirmationPhrase(preview)`
     - `StageAsync(McpProposalStageContext ctx, JsonElement arguments, CancellationToken ct)` → returns `CrudResult<McpStagedProposalData>` (validates args, rejects any sensitive secret keys, computes `SnapshotHash`, builds structured `PreviewJson` with `changes[]`, `warnings[]`, `skipped[]`, `affectedCount`, `reviewPath`).
     - `ComputeSnapshotHashAsync(JsonElement payload, IReadOnlyList<string> targetIds, CancellationToken ct)` → recomputed right before execution for optimistic concurrency!
     - `ExecuteAsync(McpActionProposal proposal, McpProposalExecuteContext ctx, CancellationToken ct)` → calls existing Merchello domain services and returns `CrudResult<object>`.
   - `IMcpProposalService.cs` / `McpProposalService.cs`:
     - `StageAsync(...)`: checks double kill-switch (`AllowEnable` + `Enabled` + `AllowWriteProposals`), enforces velocity/blast-radius preview caps, delegates to matching `IMcpProposalHandler.StageAsync`, persists `McpActionProposal`, writes `AuditTrailEntry` (`Action = Created`, `ActionDescription = "mcp.proposal.staged"`).
     - `ExecuteAsync(proposalId, typedConfirmation, currentUser, ct)`:
       1. Verifies double kill-switch is still ON.
       2. Loads proposal; checks `Status == Pending` and `ExpiresAtUtc > utcNow`.
       3. Verifies `currentUser` holds **all** `RequiredPermissions` (fresh RBAC check).
       4. Verifies `ConfirmationPhrase` if `RequiresTypedConfirm == true` (case-insensitive trimmed exact match; `400 confirmation_mismatch` otherwise).
       5. Enforces hourly execution cap (`<= 20/hr`) and daily affected-record cap (`<= 500/day`).
       6. Recomputes `SnapshotHash`; returns `409 proposal_stale` if drifted.
       7. Runs **atomic CAS** (`ExecuteUpdateAsync`: `WHERE Id == id && Status == Pending && ExpiresAtUtc > utcNow` → `Status = Executing, ConfirmedByUserKey = ...`). Returns `409 proposal_not_pending` if `rows != 1`.
       8. Executes `handler.ExecuteAsync(...)`; updates status to `Executed` (with `ResultJson`) or `Failed` (with `ErrorCode`), writes `AuditTrailEntry`.
     - `CancelAsync(proposalId, currentUser, ct)` — marks `Cancelled` + audits.
     - `CompleteProviderHandoffAsync(proposalId, submittedSecretsAndFields, currentUser, ct)` — merges Backoffice-submitted secret fields directly with the proposal's staged non-secret fields, saves via provider manager (encrypted by `IProviderSettingsProtector`), marks proposal `Executed` (NEVER storing secrets inside `McpActionProposal.PayloadJson` or `ResultJson`!), and audits!
     - `QueryProposalsAsync(...)`, `GetProposalAsync(id)`.
2. **Backoffice Proposals Controller (`src/Merchello/Controllers/McpProposalsApiController.cs`):**
   - Inherits `MerchelloApiControllerBase` (exclusively Umbraco Backoffice OpenIddict auth — MCP bearer tokens can **never** authenticate here!).
   - Explicit granular policies (or audited dynamic per-proposal permission verification inside the action body + `SettingsRead` / `CatalogWrite` / etc. — ensure `BackofficeControllerAuthorizationCoverageTests` stays 100% green!):
     - `GET /umbraco/api/v1/mcp/proposals` (`McpProposalPageDto`)
     - `GET /umbraco/api/v1/mcp/proposals/{id:guid}` (`McpProposalDetailDto`)
     - `POST /umbraco/api/v1/mcp/proposals/{id:guid}/execute` (`ExecuteMcpProposalDto`)
     - `POST /umbraco/api/v1/mcp/proposals/{id:guid}/cancel`
     - `POST /umbraco/api/v1/mcp/proposals/{id:guid}/complete-handoff` (`CompleteProviderHandoffDto`, `[Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]`)

#### Verification Gate (Phase 4)
- Unit + integration tests (`src/Merchello.Tests/Mcp/McpProposalEngineTests.cs` & `McpWriteForbiddenGuardTests.cs`):
  - **Forbidden-guard reflection test** asserts zero `IMcpTool` or `McpActionKind` exists for refunds, payment capture/void, order delete, GDPR erase, customer PII export, RBAC mutation, or `execute_*`.
  - Typed confirmation mismatch rejects without calling handler.
  - Expired proposal (`ExpiresAtUtc < now`) returns `409` without calling handler.
  - Stale `SnapshotHash` returns `409` when underlying entity changed between stage and execute.
  - Concurrent double-execute race (two simultaneous tasks) executes the handler **exactly once** and returns `409` to the second caller.
  - Attempting to call `/umbraco/api/v1/mcp/proposals/{id}/execute` with an MCP OAuth or API Key bearer token fails with `401`/`403`.
  - `BackofficeControllerAuthorizationCoverageTests` passes 100%.

---

### Phase 5 — Guided Store Setup, Tax, Warehouse, Shipping, Marketing & Zero-Secret Provider Handoff Tools

**Goal:** Deliver the complete conversational onboarding experience — letting a merchant explain their business in plain English to ChatGPT/Claude and have Merchello stage their entire store configuration, tax, warehouses, shipping, emails, discounts, and zero-secret provider handoffs.

#### Deliverables (`src/Merchello.Core/Mcp/Tools/Stage/` + `Proposals/Handlers/`)
Implement each `IMcpProposalHandler` + paired `stage_*` `IMcpTool`:

1. **`stage_store_setup`** (`setup:stage` / `Merchello.Settings.Write`):
   - Validates `CompleteStoreSetupDto` (store name, mode `simple|advanced`, currency, country, tax group/rate, shipping taxability, initial warehouse/location, shipping regions & flat-rate options, optional sample data).
   - Diff preview shows every entity that will be created/updated; typed confirm `APPLY SETUP`.
   - Executes via `IStoreSetupService.CompleteSetupAsync()`.
2. **`stage_update_store_settings`** (`setup:stage` / `Merchello.Settings.Write`):
   - Partial patch for store identity, policies URLs, checkout branding/terms, email sender/theme, low-stock threshold, `DisplayPricesIncTax`, `ShowStockLevels`, invoice reminders, abandoned checkout schedule.
   - Respects `IsCurrencyLocked` invariant; diff shows exact old → new fields; executes via `IMerchelloStoreSettingsService`.
3. **`stage_tax_setup`** (`setup:stage` / `Merchello.Settings.Write`):
   - Creates/updates tax groups, country/region tax rates, shipping tax overrides, and non-sensitive manual tax provider settings (`isShippingTaxable`, `shippingTaxGroupId`).
   - Typed confirm `APPLY TAX`; executes via `ITaxService` + `ITaxProviderManager`.
4. **`stage_warehouse_and_shipping_setup`** (`setup:stage` / `Merchello.Settings.Write`):
   - Creates/updates supplier, warehouse, service regions, flat-rate shipping options, regional shipping costs, weight tiers, and postcode rules (enforcing `Simple Mode` single-warehouse guard!).
   - Typed confirm `APPLY SHIPPING`; executes via `ISupplierService`, `IWarehouseService`, `IShippingOptionService`.
5. **`stage_provider_handoff`** (`providers:stage` / `Merchello.Providers.Manage`):
   - Supports all 6 provider families: `payment`, `shipping`, `tax`, `fulfilment`, `exchange-rate`, `address-lookup`.
   - Loads `GetConfigurationFieldsAsync()` for the chosen provider alias.
   - **Hard security check:** Inspects submitted `configuration` keys against `ProviderSettingsMaskingHelper.GetSensitiveKeys(fields)` AND scans all submitted string values with `McpOutputFilter.ContainsSecretPattern(...)`. If any secret key or secret-looking token is present, **immediately rejects the tool call** with an instructive error: *"Never pass API keys or secrets through chat. Omit sensitive fields — Merchello will generate a secure Backoffice handoff link where the merchant enters them directly."*
   - Forces `IsTestMode = true` when creating a new payment provider so live billing can never be silently flipped on.
   - Computes exact webhook URL (e.g., `{baseUrl}/umbraco/merchello/webhooks/payments/{alias}` or `/fulfilment/{alias}`) and lists required secret field labels in `PreviewJson`.
   - Returns `reviewPath = "/umbraco/section/merchello/workspace/merchello-providers?mcpHandoff={proposalId}"` so the merchant clicks once, pastes ONLY the secret keys into Umbraco Backoffice, saves, and then tells ChatGPT/Claude to run `test_payment_provider`!
6. **`stage_email_configuration`** (`setup:stage` / `Merchello.Settings.Write`):
   - Creates or updates an email configuration for a valid topic & template (`IEmailConfigurationService`, `IEmailTopicRegistry`).
7. **`stage_discount`** & **`stage_upsell_rule`** (`discounts:stage` / `Merchello.Discounts.Write`):
   - Stages percentage/fixed/free-shipping/BOGO discount or rule-based upsell with dry-run validation (`IDiscountService`, `IUpsellService`).

#### Verification Gate (Phase 5)
- End-to-end integration tests (`src/Merchello.Tests/Mcp/McpOnboardingWorkflowTests.cs`):
  - Start from empty store → `get_setup_status` → `stage_store_setup` → Backoffice `ExecuteAsync("APPLY SETUP")` → verify `MerchelloStore`, `TaxGroup`, `Warehouse`, `ShippingOption`, and updated checklist!
  - `stage_provider_handoff` with a Stripe `secretKey` or `sk_live_...` value in arguments is **hard-rejected** with zero DB writes!
  - `stage_provider_handoff` with non-secret Stripe settings succeeds → Backoffice `CompleteProviderHandoffAsync` supplies secret keys → verify secrets are encrypted in `ProviderConfiguration`, masked on `list_configured_providers`, and **never** appear in `McpActionProposal` or `AuditTrailEntries`!
  - `stage_warehouse_and_shipping_setup`, `stage_tax_setup`, `stage_discount`, `stage_upsell_rule`, `stage_email_configuration` all stage, preview, and execute cleanly.

---

### Phase 6 — AI-Assisted Product Import (`DataSync`), Catalog Staging & Safe Order Ops

**Goal:** Let merchants drop any messy supplier CSV, Excel paste, Shopify export, or plain-English product list into ChatGPT/Claude and have it land as a validated, clean `DataSyncSession` ready for 1-click Commit (with Revert!) in Merchello — plus safe catalog & operational staging tools.

#### Deliverables
1. **DataSync MCP Bridge (`src/Merchello.Core/DataSync/` + `src/Merchello.Core/Mcp/Tools/Stage/`):**
   - Add a clean helper/method on `IDataSyncService` (or adapter helper calling `CreateSessionFromUploadAsync` with an in-memory UTF-8 CSV `MemoryStream`) so MCP can create real `DataSyncSession`s without duplicating import logic!
   - Enforce safe batch caps (`MaxRowsPerMcpImport = 500`, `MaxImportCsvBytes = 5_242_880`) and strictly respect `EntityType` permissions (`Products`/`Inventory` → `Catalog.Write`; never allow `Customers` PII import without `Customers.Write` or `Orders` without `Orders.Write`).
   - MCP Tools:
     - **`stage_product_import`** (`catalog:stage` / `Merchello.Catalog.Write`): accepts either structured JSON products (converted deterministically to Merchello's canonical CSV schema — title, handle/slug, product type, tax group, vendor, options, variant SKUs, prices, compare-at prices, stock, warehouse code, weight, HS code, descriptions, image URLs) OR raw CSV text + optional `sourceAdapterAlias` (e.g. `"shopify"`, `"merchello"`). Creates a real uncommitted `DataSyncSession`, runs validation, and returns:
       - `sessionId`, `totalRows`, `validRows`, `errorCount`, `warningCount`, top 20 issues, available `autoFixCodes`, and **`reviewUrl`** straight into Merchello's Import & Export Backoffice UI where the merchant reviews the grid and clicks **Commit** (with built-in **Revert**!).
     - **`patch_datasync_session`** (`catalog:stage`): patches cells or column mappings on an *uncommitted* `DataSyncSession` via `UpdateSessionAsync` / `PatchSessionCellsAsync` so the AI can iterate with the user to drive errors to `0`!
     - **`apply_datasync_autofix`** (`catalog:stage`): invokes `IDataSyncService.ApplyAutoFixAsync` on an uncommitted session.
     - *(Zero `commit_datasync_session` tool in MCP — the human always commits in Backoffice!)*
2. **Individual & Bulk Catalog Staging Tools (`catalog:stage` / `Merchello.Catalog.Write`):**
   - `stage_create_product` — stages a single `ProductRoot` + options/variants + warehouse stock assignment (using `IProductService`).
   - `stage_update_product` — stages edits to an existing product/variant (name, descriptions, SEO, prices, stock, tax group, collections, availability) with before/after diff.
   - `stage_bulk_catalog_update` — explicit `productIds[]` (max `100` variants per proposal, no wildcards!) for price adjustment, tax group assignment, collection add/remove, or stock adjustment; requires typed confirm `UPDATE N VARIANTS`.
   - `stage_manage_collection`, `stage_manage_product_type`, `stage_manage_filter_group` — create/update taxonomy structures.
3. **Safe Operational Order Staging Tools (`orders:stage`):**
   - `stage_create_manual_order` (`Merchello.Orders.Write`) — stages a manual order preview with calculated totals via `ICheckoutService` / `IInvoiceService`; requires typed confirm `CREATE ORDER`.
   - `stage_add_order_note` (`Merchello.Orders.Write`) — stages an internal note on an invoice/order.
   - `stage_release_supplier_fulfilment` (`Merchello.Orders.Fulfil`) — stages release of a paid `ExplicitRelease` Supplier Direct order; requires typed confirm `RELEASE FULFILMENT`.

#### Verification Gate (Phase 6)
- End-to-end integration tests (`src/Merchello.Tests/Mcp/McpDataSyncAndCatalogTests.cs`):
  - `stage_product_import` with 10 structured multi-variant products creates a `DataSyncSession` with 0 errors and returns a valid `reviewUrl`; committing that session via `IDataSyncService.CommitSessionAsync` creates all `ProductRoot`s, `Product` variants, options, and warehouse stock accurately.
  - `stage_product_import` with deliberate invalid rows returns structured errors; `patch_datasync_session` + `apply_datasync_autofix` resolves them without mutating live catalog tables until human commit.
  - `stage_bulk_catalog_update` rejects >100 variants and rejects empty/wildcard target lists.
  - Verify zero `commit_datasync_session` or `delete_product` tools exist in `IMcpToolRegistry`.

---

### Phase 7 — Shared Core Alignment with `Umbraco.Community.Merchello.AI`

**Goal:** Give in-backoffice `Umbraco.AI` Copilot users the exact same setup, health-check, provider-overview, DataSync inspection, and proposal-staging intelligence with zero duplicated business logic.

#### Deliverables (`src/Merchello.AI/`)
- Respect `AGENTS.md` singleton rule: every `AIToolBase` injects `IServiceScopeFactory` and resolves `IMerchelloAIToolAuthorizer` + scoped services inside a scope.
- Add read-only tools + scopes:
  - `GetSetupStatusTool` (`MerchelloSetupReadScope`, checks `Merchello.Settings.Read`)
  - `GetHealthChecksTool` (`MerchelloSetupReadScope`, checks `Merchello.Settings.Read`)
  - `GetProvidersOverviewTool` (`MerchelloSetupReadScope`, checks `Merchello.Settings.Read` or `Merchello.Providers.Manage` — masked secrets only!)
  - `GetDataSyncOverviewTool` (`MerchelloCatalogReadScope`, checks `Merchello.Catalog.Read`)
- Add opt-in staging scope (`MerchelloSetupStageScope`) exposing `StageStoreSetupTool`, `StageProductImportTool`, and `StageProviderHandoffTool` — all delegating straight to `IMcpProposalService` (`CredentialKind = "copilot"`) so proposals staged by in-backoffice Copilot appear in the **exact same Backoffice Proposal Review UI** and obey all 10 guardrail layers!
- Update `src/Merchello/Client/src/localization/` with `uaiToolScope_merchelloSetupReadLabel/Description` and `uaiToolScope_merchelloSetupStageLabel/Description`.
- Enrich `MerchelloKnowledgeSet` with concise guidance on setup workflow, DataSync staging, and zero-secret provider handoffs.

#### Verification Gate (Phase 7)
- Update & pass `MerchelloAIToolsTests.cs`, `MerchelloAIToolAuthorizerTests.cs`, and `MerchelloAIEntityAdaptersTests.cs`.
- Verify `Umbraco.Community.Merchello.AI` builds cleanly with zero warnings.

---

### Phase 8 — Native Umbraco v17/v18 Backoffice UI (Lit + UUI)

**Goal:** Deliver a zero-bolt-on, native Umbraco Backoffice experience for connecting ChatGPT/Claude, managing OAuth apps & API keys, reviewing/approving staged AI proposals, completing zero-secret provider handoffs, and launching AI-assisted setup from the Getting Started dashboard.

> Follow every rule in `docs/internal/backoffice-ui.md`: UUI/Umbraco primitives (`uui-box`, `umb-property-layout`, `umb-table`, `uui-dialog-layout`, `umb-body-layout`), explicit `label` on all UUI controls, `var(--merchello-color-warning-status-background, #8a6500)` + `#fff` on compact warning chips, `formatCurrency`/`formatNumber` (no `.toFixed()`), strict TS (no `any`), and `UmbPathPattern` navigation helpers.

#### Deliverables (`src/Merchello/Client/src/`)
1. **API Client & Types (`src/api/merchello-api.ts` + `src/mcp/types/mcp.types.ts`):**
   - Typed DTOs mirroring C# DTOs identically (`camelCase`).
   - API helpers for MCP overview, self-test, OAuth grants, API keys, OAuth consent request (`get`/`approve`/`deny`), proposals (`list`/`get`/`execute`/`cancel`/`completeHandoff`).
2. **Settings → "AI & MCP" Tab (`src/settings/components/store-configuration-tabs.element.ts` + `src/mcp/components/mcp-settings-tab.element.ts`):**
   - Toggle **Enable MCP Server** + toggle **Allow AI Write Proposals** (shows read-only warning callout if host `appsettings.json` kill-switch `AllowEnable` is `false`).
   - **Quick Connect Card:**
     - Copyable MCP Server URL (`https://.../merchello/mcp`)
     - Tabs/instructions for **Claude.ai / ChatGPT** (1-click OAuth URL paste), **Claude Desktop / Cursor / Claude Code** (copyable JSON snippet using `mcp-remote` or direct HTTP + scoped API key), and **Localhost Dev Tunnel tip** (VS Dev Tunnels / Cloudflare Tunnel for cloud ChatGPT/Claude during local dev).
     - **"Test MCP Connection"** button running `POST /umbraco/api/v1/mcp/self-test` with live status output (protocol version, tool count, resource count).
   - **Connected AI Apps (`umb-table`):** App name, granted scopes badges, authorizing user, last used, **Disconnect** (`UMB_CONFIRM_MODAL`).
   - **Scoped API Keys (`umb-table` + `merchello-mcp-api-key-modal`):** Create key with scope checkboxes (disabled for scopes the current user lacks!), one-time copy box for `mch_live_...`, expiry, and **Revoke**.
   - **Pending AI Proposals (`umb-table`):** Live list of pending/recent proposals with status badge, action kind, expiry countdown, and **Review & Apply** / **Cancel** buttons.
3. **OAuth 2.1 Consent Flow (`src/mcp/modals/mcp-oauth-consent-modal.element.ts`):**
   - Detected on `?mcpAuthorize={id}` inside the Overview dashboard / root workspace once Umbraco auth initializes.
   - Fetches authorize request details, clearly displays requesting app name, target redirect origin, granted scopes (plain-English descriptions), write-proposal opt-in checkbox (only if enabled & permitted), and **Approve** / **Deny** buttons; redirects browser cleanly to the server-validated callback URL.
4. **Proposal Diff Review & Typed Confirm Modal (`src/mcp/modals/mcp-proposal-review-modal.element.ts`):**
   - Displays title, summary, expiry warning, structured before/after diff table (`changes[]`), warnings & skipped items (`skipped[]`), non-autofocused typed confirmation input matching `confirmationPhrase`, and **Apply Changes** / **Cancel Proposal** actions.
   - Handles `409 proposal_stale` gracefully with clear explanation to ask the AI for a fresh preview.
5. **Zero-Secret Provider Handoff Flow (`src/providers/` + `src/mcp/modals/mcp-provider-handoff-modal.element.ts`):**
   - Deep-link `?mcpHandoff={proposalId}` opens a clean handoff modal showing:
     - AI-prepared non-sensitive configuration summary (provider, display name, Test Mode badge, options)
     - Copyable **Webhook URL** & provider dashboard checklist
     - **ONLY the sensitive fields (`type="password"`)** to paste directly into Umbraco Backoffice
     - **Save Provider Securely** button → calls `POST /umbraco/api/v1/mcp/proposals/{id}/complete-handoff` and offers a **"Run Test Payment Session"** check!
6. **Getting Started & Overview Integration (`overview-dashboard.element.ts` & `store-setup-wizard.element.ts`):**
   - Add a pending-proposals banner on Overview when 1+ MCP proposals await human approval (direct click opens review modal!).
   - Add a clean **"Prefer to set up with Claude or ChatGPT?"** action on the Setup Wizard & Getting Started card linking straight to Settings → AI & MCP!

#### Verification Gate (Phase 8)
- Vitest component & unit tests (`src/Merchello/Client/src/mcp/**/*.test.ts`):
  - Settings tab renders disabled state, host-locked state, self-test output, connected apps disconnect, and API key creation/one-time display.
  - OAuth consent modal handles approve/deny and hides scopes the user lacks.
  - Proposal review modal enforces typed confirmation before enabling Apply and renders stale/expired states cleanly.
  - Provider handoff modal renders ONLY secret fields for input and never echoes secrets into state/logs.
- `Push-Location src/Merchello/Client; npm run test:run; npm run build; Pop-Location` passes with zero TS/lint/build errors.

---

### Phase 9 — Developer Pre-Install Experience: `llms.txt`, Agent Skill & Umbraco MCP Pairing

**Goal:** Make setting up Merchello **in code** (before/during Umbraco site build) just as effortless as configuring the running store — working seamlessly alongside Umbraco's official `@umbraco-cms/mcp-dev`.

#### Deliverables
1. **`llms.txt` & `llms-full.txt` Generation (`scripts/generate-llms-txt.ps1` + `.github/workflows/docs.yml`):**
   - Generates concise `docs/documentation/llms.txt` (curated index of all Merchello docs with short descriptions and canonical URLs) and `docs/documentation/llms-full.txt` (concatenated key getting-started, storefront, checkout, provider, API, and MCP guides) during docs builds so ChatGPT, Claude, Cursor, and Windsurf can ingest authoritative Merchello v2/v3 docs in one fetch.
2. **Installable Merchello Developer Agent Skill (`skills/merchello-umbraco-setup/`):**
   - `SKILL.md`: Step-by-step playbook for AI coding agents (Claude Code, Cursor, Antigravity, VS Code Copilot, Codex) covering:
     1. Installing `Umbraco.Community.Merchello` (v2 for Umbraco 17 LTS / v3 for Umbraco 18), wiring `builder.CreateUmbracoBuilder().AddMerchello()` in `Program.cs`, and choosing SQLite vs SQL Server.
     2. Pairing **Umbraco's official Developer MCP (`@umbraco-cms/mcp-dev`)** (for creating Document Types, Data Types, Media, Content pages) with **Merchello's built-in MCP (`/merchello/mcp`)** (for configuring store settings, tax, shipping, provider handoff, and staging DataSync product imports).
     3. Scaffolding storefront Razor views (`Product` views, basket/mini-cart, currency/country switcher, checkout integration, Content Delivery API for headless SPAs) without duplicating Merchello's single-source-of-truth calculations.
     4. Writing custom `IPaymentProvider` / `IShippingProvider` / `ITaxProvider` / `IFulfilmentProvider` extensions and registering external assemblies via `AddMerchello(pluginAssemblies)`.
   - `references/` folder with verified, up-to-date code templates (`program-cs.md`, `storefront-views.md`, `umbraco-mcp-pairing.md`, `custom-providers.md`).
3. **Developer & Merchant Documentation (`docs/documentation/ai/` + `mkdocs.yml` + `docs/internal/`):**
   - `docs/documentation/ai/mcp-server.md`: Complete guide for connecting **ChatGPT**, **Claude.ai**, **Claude Desktop**, **Cursor**, and **Claude Code**; security architecture (10 guardrails + zero-secret provider handoff); full tool/resource/prompt catalog; troubleshooting (`localhost` dev tunnels, reverse proxies, `PublicBaseUrl`).
   - `docs/documentation/ai/developer-setup-with-ai.md`: How to combine `llms.txt` + Merchello Agent Skill + Umbraco's `@umbraco-cms/mcp-dev` + Merchello MCP to go from `dotnet new umbraco` to a live store in minutes.
   - Update `mkdocs.yml`, `docs/internal/services-and-apis.md`, `docs/internal/events-jobs-caching.md`, and `docs/future/README.md`.

#### Verification Gate (Phase 9)
- `.\scripts\generate-llms-txt.ps1` generates valid `llms.txt` & `llms-full.txt` with zero broken links.
- `mkdocs build --strict` passes with zero warnings/errors.

---

### Phase 10 — Adversarial Security Audit, Cross-Provider Verification & Final Release Gate

**Goal:** Prove every security invariant, concurrency boundary, SQLite + SQL Server migration path, and full-solution test suite holds under adversarial conditions before shipping.

#### Deliverables (`src/Merchello.Tests/Mcp/McpSecurityHardeningTests.cs`)
1. **Adversarial Security Test Suite:**
   - **OAuth attacks:** PKCE verifier tampering, auth code replay, unregistered/open-redirect URI, `javascript:` URI, refresh-token replay triggers full grant family revocation, expired code/token rejected.
   - **RBAC & privilege escalation:** User with `Catalog.Read` only cannot mint an API key or approve an OAuth grant with `catalog:stage` or `orders:read`; revoking a user's Umbraco group permission immediately blocks an already-issued active OAuth token and API key.
   - **Zero-secret guarantee:** Fuzz all `stage_*` tools (especially `stage_provider_handoff`) with secret keys (`secretKey`, `apiKey`, `webhookSecret`, `password`, `sk_live_...`, `whsec_...`) — every call rejected; verify zero secrets exist in `McpActionProposal`, `AuditTrailEntry`, or any MCP read response.
   - **Prompt-injection parity:** Canary payloads embedded in `ProductRoot.RootName`, `Invoice` notes, `Customer` name, and CSV cells come back wrapped in `<untrusted>` with any breakout tags neutralized.
   - **Write engine invariants:** Forbidden-action reflection guard, typed-confirm bypass attempts, stale `SnapshotHash`, expired proposals, concurrent double-execute CAS race, velocity caps (hourly executions & daily records), MCP bearer token rejected on all Backoffice `/execute` endpoints.
   - **Kill switches:** Flipping `MerchelloStore.Mcp.Enabled = false`, `AllowWriteProposals = false`, or `Merchello:Mcp:AllowEnable = false` takes effect immediately even for pending proposals and active tokens.
   - **UCP coexistence:** Verify `WellKnownController` (`/.well-known/ucp`, `/.well-known/oauth-authorization-server`, `/.well-known/oauth-protected-resource`) and `McpWellKnownController` (`/.well-known/oauth-protected-resource/merchello/mcp`, `/.well-known/oauth-authorization-server/merchello/oauth`) both pass simultaneously with zero route ambiguity.
2. **Full Repository Verification Gate:**
   - `Push-Location src/Merchello/Client; npm ci; npm run test:run; npm run build; Pop-Location`
   - `dotnet restore src/Merchello.sln`
   - `dotnet build src/Merchello.sln --no-restore` (zero warnings in new code)
   - `dotnet test src/Merchello.Tests/Merchello.Tests.csproj --no-build` (100% green, including `BackofficeControllerAuthorizationCoverageTests` and all `Mcp*` tests)
   - `mkdocs build --strict` (100% green)
   - Manual smoke checklist (documented at end of PR):
     - Enable MCP in Backoffice → run self-test → connect via Claude/ChatGPT over HTTPS/dev tunnel → complete `setup_new_store` → run `stage_product_import` → commit in DataSync → run `stage_provider_handoff` for Stripe → paste test keys in Backoffice → run `test_payment_provider` → run `go_live_checklist` → disconnect app → verify immediate `401`.

---

## 6. Quick Phase-Tracking Checklist for Autonomous Agents

| Phase | Focus | Primary Gate |
| --- | --- | --- |
| **Phase 0** | Schema (`McpJson` + 6 tables), dual migrations, factories, scopes, crypto/output filters, audit | `add-migration.ps1` + `McpCryptoAndSecurityTests` |
| **Phase 1** | OAuth 2.1 + PKCE + DCR, Scoped API Keys, dual authenticator, admin API, cleanup job | `McpOAuthAndAuthTests` + `BackofficeControllerAuthorizationCoverageTests` |
| **Phase 2** | Streamable HTTP JSON-RPC dispatcher (`/merchello/mcp`), Resources, Guided Prompts, self-test | `McpProtocolDispatcherTests` |
| **Phase 3** | Full read-only & diagnostic tool suite (setup, health, providers, catalog, DataSync, orders, analytics) | `McpReadToolsTests` |
| **Phase 4** | 10-layer `McpProposalService` engine + Backoffice-only execution API | `McpProposalEngineTests` + `McpWriteForbiddenGuardTests` |
| **Phase 5** | Onboarding & config `stage_*` tools + Zero-Secret Provider Handoff (`stage_provider_handoff`) | `McpOnboardingWorkflowTests` |
| **Phase 6** | AI-assisted `DataSync` product import staging (`stage_product_import`), catalog & safe order staging | `McpDataSyncAndCatalogTests` |
| **Phase 7** | Shared core reuse in `Umbraco.Community.Merchello.AI` (Copilot tools & scopes) | `MerchelloAIToolsTests` |
| **Phase 8** | Native Lit/UUI Backoffice UI (Settings tab, OAuth consent, diff/confirm modal, provider handoff, Getting Started) | `npm run test:run` + `npm run build` |
| **Phase 9** | `llms.txt` / `llms-full.txt`, Merchello Agent Skill (`SKILL.md`), Umbraco MCP pairing docs | `generate-llms-txt.ps1` + `mkdocs build --strict` |
| **Phase 10** | Adversarial security suite, UCP coexistence, full `.NET` + `Client` + `Docs` release gate | Full CI green |
