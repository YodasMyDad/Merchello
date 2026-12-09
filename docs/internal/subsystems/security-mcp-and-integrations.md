# Security, RBAC, GDPR, Built-In MCP, Umbraco.AI & Umbraco Automate

Code-verified internal reference for Merchello's security, privacy, AI, and workflow-automation boundaries (extracted from `AGENTS.md` + preserved security specs).
See [architecture.md](../architecture.md), [services-and-apis.md](../services-and-apis.md), and [backoffice-ui.md](../backoffice-ui.md).

## 1. Backoffice Auth, Granular RBAC & Refund Caps

- **Section, Action & Store-Scope Policies:** Every Merchello backoffice controller (`MerchelloApiControllerBase`) and `MerchelloPresenceHub` MUST enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` (`Constants.Sections.Merchello`), never `SectionAccessContent`. Every action MUST declare an explicit granular policy (`MerchelloAuthorizationPolicies.*` backed by **18** Umbraco User Group `Merchello.*` permission verbs via `MerchelloPermissionAuthorizationHandler` + `IMerchelloPermissionEvaluator`, verified by `BackofficeControllerAuthorizationCoverageTests`), except shared shell lookups and dynamic dispatchers (`ActionsApiController`, `DataSyncApiController`, `MerchelloDataSyncHub`). By-ID endpoints in `OrdersApiController`, `PaymentsApiController`, and `ActionsApiController` (plus `InvoiceService.GetInvoicesByBillingEmailAsync`) enforce `MatchesStoreScope(storeContext)` (`404` on cross-store access).
- **Modes (`Merchello:Authorization`):** Supports `Enforce` (default), `AuditOnly`, and `LegacySectionOnly`.
- **Refund Caps:** Native Umbraco `IGranularPermission` (`MerchelloRefundCap` via `MerchelloRefundCapPermissionMapper`), evaluated in **store currency** by `IRefundAuthorizationService` inside `PaymentService`'s per-invoice refund lock (`RefundInvoiceLocks`), counting both succeeded and non-voided pending refund rows toward optional per-invoice cumulative anti-split enforcement.
- **Upgrade Backfill & Privilege Guard:** `EnsureMerchelloPermissionsHandler` runs a one-time idempotent backfill (`Merchello.GranularPermissionsSeeded.v1`; any future brand-new verbs MUST use a new versioned key `.v2`+). `MerchelloUserGroupPrivilegeGuardHandler` blocks non-admin privilege escalation on `UserGroupSavingNotification` (including switching off `EnforcePerInvoiceCumulative` even at a lower per-refund amount) and fails closed by cancelling the save on unexpected exceptions.

## 2. Customer Lifecycle, Merge & GDPR Compliance

- **Zero-History Hard Delete (`ICustomerService.DeleteAsync`):** Permitted ONLY when the customer has zero financial/legal history (no invoices, subscriptions, returns, or active-balance gift cards). Revokes vaulted `SavedPaymentMethods` before DB delete (`CustomerService` resolves `ISavedPaymentMethodService` lazily via `IServiceProvider` to avoid circular DI with `SavedPaymentMethodService -> ICustomerService`).
- **GDPR Right-to-Erasure (`ICustomerPrivacyService.EraseCustomerAsync`):** Required for customers with financial history:
  - Scrubs PII across all **24** customer-touching tables (including `Returns` and step-22 redaction of customer `AuditTrailEntries`), deletes disk email attachments, revokes vaulted methods, optionally deletes linked Umbraco Members, and marks `Customer.IsAnonymized = true` (`anonymized-{id:N}@deleted.invalid`) while preserving financial totals, locked FX rates, and tax jurisdiction codes.
  - Emits zero-PII `CustomerErasingNotification` / `CustomerErasedNotification` (intentionally skips `CustomerSaved`/`CustomerDeleted`).
  - Anonymized customers are excluded by default from customer lists/search/counts, `SegmentCriteriaEvaluator`, `CustomerDataSyncProcessor.ExportAsync`, and `CustomerAccountApiController`.
- **DSAR Export (`IDsarExportContributor`):** Pluggable contributor pipeline exporting customer JSON records (orders, addresses, gift cards, subscriptions, returns, audit entries, etc.).
- **Atomic Customer Merge (`ICustomerMergeService`):** Merges source → target atomically with preview/conflict resolution, unique-index deduplication (`SavedPaymentMethod`, `CustomerSegmentMember`), `Return.CustomerId` re-pointing, and `DownloadLinkFactory.ReSignToken()` HMAC re-signing.

## 3. Built-In MCP Server & Guarded AI Setup (`src/Merchello.Core/Mcp/`, `Client/src/mcp/`)

- **Enablement & Kill-Switch:** Off by default (`MerchelloStore.Mcp.Enabled = false`). Host kill-switch `Merchello:Mcp:AllowEnable` (default `true`) hard-disables MCP regardless of DB state when `false`.
- **Protocol & Discovery:** Streamable HTTP JSON-RPC 2.0 (`2025-06-18`) at `/merchello/mcp` with **63** tools (43 read/diagnostic + 20 stage/DataSync), **7** `merchello://store/*` resources, and **8** guided prompts. Path-scoped OAuth discovery (`/.well-known/oauth-protected-resource/merchello/mcp` and `/.well-known/oauth-authorization-server/merchello/oauth`) is explicitly excluded from UCP `AgentAuthenticationMiddleware.IsProtocolPath()`.
- **OAuth 2.1 + PKCE (`S256`) + RFC 7591 DCR (`/merchello/oauth/*`) & Scoped API Keys (`mch_live_`):**
  - **Umbraco `SameSite=Strict` (`__Host-umbAccessToken`) Handoff (CRITICAL):** `GET /merchello/oauth/authorize` never expects an authenticated cookie on cross-site redirect from ChatGPT/Claude — it persists a 5-min opaque `McpOAuthAuthorizeRequest` and `302`-redirects into Backoffice (`?mcpAuthorize={id}`), where Umbraco login + OpenIddict consent endpoints mint the single-use 60s PKCE auth code.
  - **Strict Refresh Token Rotation & Family Revocation:** Rotating a refresh token moves the old hash into `PreviousRefreshTokenHash`; replaying any rotated token immediately revokes the entire `McpOAuthGrant` family and writes a security audit entry.
  - **RFC 8252 Redirect URI Guard (`McpCryptoHelper`):** Enforces HTTPS-only redirect URIs with RFC 8252 loopback exception (`localhost`, `127.0.0.1`, `[::1]`), rejecting fragments, embedded credentials, `javascript:`, and non-loopback LAN hosts.
- **10 Write Guardrails (STRICT):**
  1. MCP exposes ONLY read + `stage_*` tools; proposal execution and zero-secret provider handoff are Backoffice-only (`McpProposalsApiController`).
  2. `McpWriteForbiddenGuardTests` enforces via reflection that ZERO `IMcpTool` / `McpActionKind` exist for refunds, payment capture/void, order delete, GDPR erase, bulk PII export, RBAC mutation, `execute_*`, or `commit_datasync_session`.
  3. CAS `ExecuteUpdateAsync` state transition + `SnapshotHash` optimistic concurrency.
  4. Explicit typed human confirmation (`APPLY SETUP`) + live Umbraco RBAC intersection.
  5. `<untrusted>` prompt-injection isolation on merchant/customer content.
  6. Hard secret rejection (`McpOutputFilter.ContainsSensitiveKeyOrSecret`) so secrets never touch LLMs, proposals, or audit logs; `stage_provider_handoff` forces `IsTestMode = true` on new payment providers (`?mcpHandoff=`).
  7. GDPR proposal minimization: `McpMaintenanceJob` nulls `PayloadJson`/`PreviewJson` on completed proposals older than 90 days.
  8. Audit trail convention: writes `merchelloAuditTrailEntries` with `Source = "mcp"`, `EntityType = "McpOAuthGrant" | "McpApiKey" | "McpActionProposal" | "McpToolCall"`, and a truncated non-reversible IP hash prefix (`<= 45` chars).
  9. Rate limits: `"mcp-oauth"` policy (60/min), DCR (20/hr), per-credential RPM, and daily tool call quota.
  10. Backoffice deep-link trap: never call `window.history.replaceState(...)` before `modalManager.open(...)` on `?mcpAuthorize=`/`?mcpProposal=`/`?mcpHandoff=` — defer cleanup to `finally` (see [backoffice-ui.md](../backoffice-ui.md#8-routing-manifests--workspace-edge-cases)).

## 4. Umbraco.AI Companion Package (`src/Merchello.AI/`, `Umbraco.Community.Merchello.AI`)

- **Frontend:** Zero-coupling `uaiEntityAdapter` manifests live in `src/Merchello/Client/src/ai/` (no `@umbraco-ai/*` dependency).
- **Backend (`MerchelloAIComposer`):** 6 `IAIEntityAdapter`s, 7 `AIToolScopeBase` scopes (`merchello-*-read` + `merchello-setup-stage`), **25** RBAC `AIToolBase` tools (22 read-only + 3 guarded staging tools `StageStoreSetupTool`, `StageProductImportTool`, `StageProviderHandoffTool` sharing MCP proposal/DataSync guardrails), and `MerchelloKnowledgeSet`.
- **Singleton Lifetime Rule (CRITICAL):** `Umbraco.AI` registers adapters and tools as **singletons**. ALWAYS inject `IServiceScopeFactory` and resolve `IMerchelloAIToolAuthorizer` + scoped Merchello services inside a scope (never direct scoped constructor injection). `IMerchelloAIToolAuthorizer` checks `Constants.Sections.Merchello`, active/target store User Group access, and granular per-tool `Merchello.*` verbs via `HasPermission`. Host sites must install `Umbraco.AI` alongside `Umbraco.Community.Merchello.AI`.

## 5. Umbraco Automate Companion Package (`src/Merchello.Automate/`, `Umbraco.Community.Merchello.Automate`)

- **Frontend:** 5 passive `propertyEditorUi` pickers (`StorePicker`, `WarehousePicker`, `CustomerSegmentPicker`, `ProductFeedPicker`, `ServerSideActionPicker`) live in `src/Merchello/Client/src/automate/` with zero runtime dependency on Umbraco Automate.
- **Backend (`MerchelloAutomateComposer`, references `Umbraco.Automate.Core` only):** **36** store-aware triggers, **30** store-scoped actions, `MerchelloAutomateNotificationBridgeHandler` (`[NotificationHandlerPriority(2250)]`, short-circuiting on `!Enabled`, `ISeedDataInstallationState.IsInstalling`, `MerchelloAutomateRecursionContext.IsSuppressed`, or `!ITriggerSubscriptionRegistry.HasSubscribersAsync`), `MerchelloAutomateAuthorizationMiddleware` (`IActionMiddleware`), and `MerchelloTriggerDispatchAuthorizer` (`ITriggerDispatchAuthorizer`).
- **Singleton & Security Guardrails (CRITICAL):**
  - Triggers, actions, middleware, and authorizers are **singletons** — ALWAYS inject `IServiceScopeFactory` and resolve scoped services inside a scope.
  - Money-movement actions (`CapturePayment`, `VoidAuthorization`, `ProcessRefund`) require explicit opt-in `Merchello:Automate:AllowFinancialMutations = true`; `ProcessRefund` additionally enforces `IRefundAuthorizationService` store-currency caps + cumulative anti-split checks.
  - `CustomerErased` MUST remain strictly zero-PII; `CustomerUpdated` skips anonymized customers; digital product outputs MUST NOT expose signed HMAC tokens/URLs. Host sites must install `Umbraco.Automate` alongside `Umbraco.Community.Merchello.Automate`.
