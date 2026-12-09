# Audit Trail System Blueprint (`4.x`)

Append-only domain-wide compliance audit stream (SOX, PCI-DSS, GDPR) capturing who did what, when, and what changed across Merchello operations.
See [architecture.md](../internal/architecture.md), [ef-core-and-migrations.md](../internal/ef-core-and-migrations.md), [events-jobs-caching.md](../internal/events-jobs-caching.md), and [security-mcp-and-integrations.md](../internal/subsystems/security-mcp-and-integrations.md).

## 1. Status, Existing Active Usage & Required Deltas

- **Already live in codebase:**
  - `src/Merchello.Core/Auditing/Models/{AuditTrailEntry,AuditAction}.cs` (21 columns, 26 enum values), `AuditTrailEntryDbMapping.cs` (`merchelloAuditTrailEntries`, 6 indexes), `MerchelloDbContext.AuditTrailEntries`, SQLite & SQL Server migrations.
  - **`AuditTrailEntryFactory` + `CreateAuditTrailEntryParameters` are ALREADY live** (singleton in `MerchelloBuilderExtensions.Services.cs`) and actively written by:
    - `McpAuditService` (`Source = "mcp"`, truncated IP hash prefix `<= 45` chars)
    - `CustomerPrivacyService` (DSAR export, erasure compliance log, and **step-22 redaction** of existing customer `AuditTrailEntries`)
    - `CustomerMergeService` (re-points customer rows & logs merge compliance entry)
- **Unbuilt:** `AuditTrailOptions`, `FieldChange`, `ExportFormat`, `NotAuditedAttribute`, `IAuditTrailService`/`AuditTrailService`, `IAuditChangeDetector`/`AuditChangeDetector`, `IAuditUserContext`, `AuditTrailHandler`, `AuditTrailCleanupJob`, DTOs, `AuditTrailApiController`, Backoffice viewer/export UI, tests.
- **Required Deltas:**
  1. **Backward-compatible factory extension:** Extending `AuditTrailEntryFactory` with `IOptions<AuditTrailOptions>` redaction and diff fields (`FieldName`, `OldValue`, `NewValue`, `ChangesJson`, `IpAddress`, `UserAgent`, `CorrelationId`, `ParentEntityId`, `ParentEntityType`) MUST remain backward-compatible with existing `Create(CreateAuditTrailEntryParameters)` callers (`McpAuditService`, `CustomerPrivacyService`, `CustomerMergeService`).
  2. **Multi-Store (`P3`):** Add nullable `StoreId` (`Guid?`, indexed) via additive SQLite + SQL Server migration (`.\scripts\add-migration.ps1`) and filter queries via `IStoreContext` so store-restricted admins cannot view other stores' logs.
  3. **GDPR step-22 redaction alignment:** Ensure `CustomerPrivacyService` step-22 erasure redaction also scrubs customer PII in `OldValue`, `NewValue`, and `ChangesJson` once domain notifications populate them.

## 2. Configuration & Redaction (`Merchello:AuditTrail` → `AuditTrailOptions`)

| Option | Default | Behavior |
| --- | --- | --- |
| `Enabled` | `true` | Service no-ops logging when `false` |
| `RetentionDays` | `2555` (~7 yrs) | Cleanup cutoff; `<= 0` disables retention deletion |
| `IncludeIpAddress` / `IncludeUserAgent` | `true` / `true` | When `false`, factory nulls the field |
| `SensitiveFields` | `["Password", "CardNumber", "CVV", "SecurityCode"]` | Case-insensitive redaction to `"[REDACTED]"` on `OldValue`/`NewValue` & `Changes` |
| `ExcludedActions` / `ExcludedEntityTypes` | `[]` / `[]` | Skipped by `AuditTrailService` |

## 3. Services & Change Detection

- **`IAuditTrailService` (Scoped, `IEFCoreScopeProvider<MerchelloDbContext>`, append-only — no update/delete APIs):**
  - `LogAsync(LogAuditEntryParameters, ct)` (`CrudResult<AuditTrailEntry>`)
  - `LogBatchAsync(IEnumerable<LogAuditEntryParameters>, ct)` (`CrudResult<IEnumerable<AuditTrailEntry>>`)
  - `QueryAsync(AuditTrailQueryParameters, ct)` (`PaginatedList<AuditTrailEntry>`, store-scoped)
  - `GetEntityHistoryAsync(entityType, entityId, ct)` / `GetUserActivityAsync(userId, from?, to?, ct)` / `GetByCorrelationIdAsync(correlationId, ct)`
  - `ExportAsync(AuditTrailExportParameters, ct)` (`Stream` in `ExportFormat`: `Csv`, `Json`, `Pdf` via existing `PDFsharp`)
- **`IAuditChangeDetector` (Singleton) & `[NotAudited]`:** Inspects public read/write properties (skipping `[NotAudited]` and non-string `IEnumerable` navigations). Formats `DateTime` → `"O"`, `decimal` → `"F2"`, primitives/enums → `.ToString()`, complex → compact JSON.
- **`IAuditUserContext` (Web DI boundary):** Define interface in `Merchello.Core`, implement in `Merchello` using `IBackOfficeSecurityAccessor` + `IHttpContextAccessor` (fallback `(null, "System", null)`), register in `MerchelloBuilderExtensions.Services.cs`. Classify `Source` from request path: null → `"System"`, `/umbraco/backoffice`|`/umbraco/api/` → `"Backoffice"`, `/webhooks/` → `"Webhook"`, `/api/` → `"API"`, else `"Storefront"`.

## 4. `AuditTrailHandler` (`[NotificationHandlerPriority(2000)]`)

Runs alongside `InvoiceTimelineHandler`/`FulfilmentTimelineHandler` before email (`2100`) and webhooks (`2200`). Every handler wraps `LogAsync` in `try/catch`, logs warning, and **never rethrows**.
- **Deduplication rule (CRITICAL):** Do NOT duplicate events already written directly by `McpAuditService` (`Source == "mcp"`), `CustomerPrivacyService`, or `CustomerMergeService` (check source/skip `CustomerErased`/`CustomersMerged` or coordinate cleanly).
- **Entity reference notes:** `Order` has no `OrderNumber` (use `Order.Invoice?.InvoiceNumber` or order ID); use `payment.PaymentProviderAlias ?? payment.PaymentMethod`.
- **Target notification families:**
  - **Orders & Invoices:** `Order{Created,StatusChanged,CustomStatusChanged}`, `Invoice{Saved,Cancelled,Deleted}`
  - **Payments:** `Payment{Created,Captured,Voided,Refunded,Failed,DisputeOpened,DisputeResolved}`
  - **Shipments & Inventory:** `Shipment{Created,Saved,StatusChanged}`, `Stock{Adjusted,Reserved,Allocated,Released}`
  - **Catalog, Customers & Marketing:** `Product{Created,Saved,Deleted}`, `Customer{Created,Saved,Deleted}`, `Discount{Created,Saved,Deleted,CodeApplied,CodeRemoved}`
  - **Commerce (`P2`–`P5`):** `GiftCard{Created,Activated,Redeemed,Reloaded,Refunded,StatusChanged}`, `DraftOrder{Created,Converted,Expired}`, `Subscription{Created,Paused,Resumed,Cancelled,Ended}`, plus `Store`/`Market`/`PriceList` mutations as needed.

## 5. DTOs, Backoffice API & Retention Job

- **DTOs (`src/Merchello.Core/Auditing/Dtos/`, one public type per file):** `AuditTrailEntryDto`, `FieldChangeDto`, `AuditTrailEntryListItemDto`, **`AuditTrailPageDto : PaginatedList<AuditTrailEntryListItemDto>`** (concrete page DTO for OpenAPI).
- **`AuditTrailApiController` (`MerchelloApiControllerBase`, `/umbraco/api/v1/audit`, `MerchelloAuthorizationPolicies.SectionAccessMerchello` + explicit granular policy e.g. `SettingsRead` or versioned `.v2` `AuditRead` verb passing `BackofficeControllerAuthorizationCoverageTests`):**
  - `GET /` (`AuditTrailPageDto`), `GET /entity/{entityType}/{entityId:guid}`, `GET /user/{userId:guid}?from=&to=`, `GET /correlation/{correlationId:guid}`, `POST /export` (`audit-trail-{yyyy-MM-dd}.{csv|json|pdf}`).
- **`AuditTrailCleanupJob` (`BackgroundService`, `MerchelloBuilderExtensions.BackgroundJobs.cs`):**
  - Daily purge (`DateCreated < UtcNow.AddDays(-RetentionDays)` via `ExecuteDeleteAsync`; skips if `RetentionDays <= 0`).
  - Must use `HostedServiceRuntimeGate.RunIsolatedAsync`, **`WaitForSchedulingNodeAsync` + `ShouldExecuteTick`** (clustered safety), **skip while `ISeedDataInstallationState.IsInstalling`**, `ExecuteWithSqliteLockRetryAsync`, and `IServiceScopeFactory`.

## 6. Compliance Mapping & Rollout

- **Compliance:** PCI-DSS 10.2 (payment events with actor/UTC/tx metadata), SOX (immutable table, 7-yr retention, exports), GDPR Art. 17/30 (sensitive-field redaction on write, step-22 erasure scrubbing, retention purge).
- **Phases:** (1) `StoreId` migration + `AuditTrailOptions` + backward-compatible `AuditTrailEntryFactory` + `IAuditTrailService` + `IAuditChangeDetector` + `IAuditUserContext` → (2) `AuditTrailHandler` across core + `P2`–`P5` notifications (with MCP/GDPR dedup) → (3) `AuditTrailApiController` + Backoffice Lit viewer/entity-history/export UI → (4) `AuditTrailCleanupJob` + integration tests.
