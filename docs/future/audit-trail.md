# Audit Trail System — Roadmap Blueprint

Enterprise append-only audit logging capturing **who** did **what**, **when**, and **what changed** across Merchello domain operations for SOX, PCI-DSS, and GDPR compliance, forensics, and accountability.

## Status & Existing Scaffolding

**Status:** Database table, entity model, enum, EF Core mapping, and migrations are already shipped; **no services, factory, options, notification handler, cleanup job, DTOs, API controller, backoffice UI, or tests exist yet.**

| Layer | Exists in Codebase Today | Unbuilt (To Implement) |
| --- | --- | --- |
| **Domain Models** | `src/Merchello.Core/Auditing/Models/AuditTrailEntry.cs` (all 21 properties), `AuditAction.cs` (all 26 enum values) | `FieldChange.cs`, `ExportFormat.cs`, `NotAuditedAttribute.cs`, `AuditTrailOptions.cs` |
| **Persistence & Migrations** | `src/Merchello.Core/Auditing/Mapping/AuditTrailEntryDbMapping.cs` (table **`merchelloAuditTrailEntries`**, PK, lengths, `ExtendedData.ToJsonConversion(null)`, all 6 indexes); `MerchelloDbContext.AuditTrailEntries` (`DbSet`); shipped in both SQL Server (`20260220140327_Initial`) and SQLite (`20260220140323_Initial`) migrations | No initial schema migration needed unless columns/indexes change |
| **Factory & Services** | None | `AuditTrailEntryFactory`, `IAuditTrailService` / `AuditTrailService`, `IAuditChangeDetector` / `AuditChangeDetector`, parameter models, `IAuditUserContext` (web boundary abstraction) |
| **Notifications & Jobs** | All 17+ target domain notifications exist in `src/Merchello.Core/Notifications/`; priority `2000` convention established by `InvoiceTimelineHandler` and `FulfilmentTimelineHandler` | `AuditTrailHandler` (`[NotificationHandlerPriority(2000)]`), `AuditTrailCleanupJob` (`BackgroundService` + `HostedServiceRuntimeGate`), `Startup.cs` registrations |
| **API, UI & Tests** | None (see [planned-features.md](../documentation/planned/planned-features.md)) | `Auditing/Dtos/*`, `AuditTrailMappingExtensions`, `AuditTrailApiController`, Umbraco v17 Lit backoffice audit viewer/history/export UI, unit & integration tests |

## Design Principles & Architecture

- **Non-blocking:** Audit failures must never break business operations (handler catches exceptions, logs a warning, and returns).
- **Immutable:** Append-only table; no update/delete service APIs (only scheduled retention cleanup removes expired rows).
- **Queryable & Extensible:** Indexed for entity/user/date/correlation queries; custom per-event context stored in `ExtendedData`.
- **Notification-driven:** `Domain Operation → Service → Notification → AuditTrailHandler (priority 2000) → IAuditTrailService.LogAsync() → AuditTrailEntryFactory (redaction/options) → merchelloAuditTrailEntries`.
- **Dedicated table justification:** Isolates immutable compliance logs from mutable operational tables, protects operational query performance, and supports independent 7+ year retention lifecycles.

## Data Model & Schema (Already Shipped)

Table: `merchelloAuditTrailEntries` (replaces draft name `merchAuditTrail`; already mapped via `AuditTrailEntryDbMapping` and applied in `MerchelloDbContext`).

| Column | Type / Constraint | Purpose |
| --- | --- | --- |
| `Id` | `Guid` PK, required | Default `GuidExtensions.NewSequentialGuid` |
| `EntityType` / `EntityId` / `EntityReference` | `string(100)` req / `Guid` req / `string(100)?` | Target entity type (`"Invoice"`, `"Order"`, `"Product"`), ID, and human reference (invoice number, SKU) |
| `Action` / `ActionDescription` | `AuditAction` (`int`) req / `string(500)?` | Action enum value + human-readable summary |
| `FieldName` / `OldValue` / `NewValue` | `string(100)?` / `string(4000)?` / `string(4000)?` | Single-field change values (post-redaction) |
| `ChangesJson` | `string?` (`nvarchar(max)` / `TEXT`) | Serialized `Dictionary<string, FieldChange>` for multi-field diffs |
| `UserId` / `UserName` / `UserEmail` | `Guid?` / `string(255)?` / `string(255)?` | Actor identity (`"System"` when unauthenticated/background) |
| `IpAddress` / `UserAgent` | `string(45)?` (IPv6 max) / `string(500)?` | Request metadata (null when disabled in options) |
| `DateCreated` | `DateTime` req | UTC timestamp (`DateTime.UtcNow`) |
| `CorrelationId` / `Source` | `Guid?` / `string(50)?` | Links multi-step flows (e.g., checkout); origin (`"Backoffice"`, `"API"`, `"Webhook"`, `"Storefront"`, `"System"`) |
| `ParentEntityId` / `ParentEntityType` | `Guid?` / `string(100)?` | Parent linkage for roll-up queries (e.g., `InvoiceId` / `"Invoice"` on Order & Payment entries) |
| `ExtendedData` | `Dictionary<string, object>` req (JSON max) | Extensible event metadata via `.ToJsonConversion(null)`; read via `.UnwrapJsonElement()` |

**Existing indexes (6):** `EntityType`, `EntityId`, `UserId`, `DateCreated`, `CorrelationId`, and composite `(EntityType, EntityId, DateCreated)`.

**`AuditAction` enum (already shipped in `Models/AuditAction.cs`):**
- Lifecycle: `Created = 10`, `Updated = 20`, `Deleted = 30`
- Status: `StatusChanged = 100`, `Activated = 101`, `Deactivated = 102`, `Cancelled = 103`, `Completed = 104`
- Financial: `PaymentReceived = 200`, `PaymentRefunded = 201`, `PriceChanged = 202`, `DiscountApplied = 203`, `DiscountRemoved = 204`
- Inventory: `StockReserved = 300`, `StockAllocated = 301`, `StockReleased = 302`, `StockAdjusted = 303`
- Fulfillment: `ShipmentCreated = 400`, `ShipmentUpdated = 401`, `Shipped = 402`, `Delivered = 403`
- Access & Security: `Viewed = 500`, `Exported = 501`, `AccessGranted = 502`, `AccessRevoked = 503`
- Custom: `Custom = 900`

## Configuration & Sensitive Data Redaction

Bind `AuditTrailOptions` to `Merchello:AuditTrail` (`IOptions<AuditTrailOptions>`):

| Option | Type | Default | Behavior |
| --- | --- | --- | --- |
| `Enabled` | `bool` | `true` | Master toggle; service no-ops logging when `false` |
| `RetentionDays` | `int` | `2555` (~7 yrs) | Cleanup cutoff; `<= 0` disables retention deletion |
| `IncludeUserAgent` | `bool` | `true` | When `false`, factory clears `UserAgent` |
| `IncludeIpAddress` | `bool` | `true` | When `false`, factory clears `IpAddress` |
| `SensitiveFields` | `List<string>` | `["Password", "CardNumber", "CVV", "SecurityCode"]` | Case-insensitive field names redacted to `"[REDACTED]"` |
| `ExcludedActions` | `List<AuditAction>` | `[]` | Actions skipped by `AuditTrailService` |
| `ExcludedEntityTypes` | `List<string>` | `[]` | Entity types skipped by `AuditTrailService` |

**`AuditTrailEntryFactory`** (Singleton; injects `IOptions<AuditTrailOptions>`):
- `AuditTrailEntry Create(LogAuditEntryParameters parameters)` — sets `Id = GuidExtensions.NewSequentialGuid` (property, not method), `DateCreated = DateTime.UtcNow`, and `ExtendedData = parameters.ExtendedData ?? []`.
- Redacts non-null `OldValue`/`NewValue` when `FieldName` matches `SensitiveFields` (`OrdinalIgnoreCase`); for `Changes`, replaces matching dictionary entries with `FieldChange { OldValue = "[REDACTED]", NewValue = "[REDACTED]" }` before JSON-serializing to `ChangesJson`.
- Drops `IpAddress` / `UserAgent` unless enabled in `AuditTrailOptions`.

## Service Layer & Change Detection

### `IAuditTrailService` (Scoped: `AuditTrailService`)

```csharp
public interface IAuditTrailService
{
    Task<CrudResult<AuditTrailEntry>> LogAsync(LogAuditEntryParameters parameters, CancellationToken ct = default);
    Task<CrudResult<IEnumerable<AuditTrailEntry>>> LogBatchAsync(IEnumerable<LogAuditEntryParameters> entries, CancellationToken ct = default);
    Task<PaginatedList<AuditTrailEntry>> QueryAsync(AuditTrailQueryParameters parameters, CancellationToken ct = default);
    Task<IEnumerable<AuditTrailEntry>> GetEntityHistoryAsync(string entityType, Guid entityId, CancellationToken ct = default);
    Task<IEnumerable<AuditTrailEntry>> GetUserActivityAsync(Guid userId, DateTime? from = null, DateTime? to = null, CancellationToken ct = default);
    Task<IEnumerable<AuditTrailEntry>> GetByCorrelationIdAsync(Guid correlationId, CancellationToken ct = default);
    Task<Stream> ExportAsync(AuditTrailExportParameters parameters, CancellationToken ct = default);
}
```

- Uses `IEFCoreScopeProvider<MerchelloDbContext>` (`ExecuteWithContextAsync`, `SaveChangesAsync(ct)`, `scope.Complete()`; never manual `BeginTransactionAsync`). See [ef-core-and-migrations.md](../internal/ef-core-and-migrations.md).
- Respects `Enabled`, `ExcludedActions`, and `ExcludedEntityTypes` before persisting.
- **Parameter models** (one public type per file in `Auditing/Services/Parameters/` and `Auditing/Models/`):
  - `LogAuditEntryParameters`: `required EntityType`, `required EntityId`, `EntityReference?`, `required Action`, `ActionDescription?`, `FieldName?`, `OldValue?`, `NewValue?`, `Dictionary<string, FieldChange>? Changes`, `UserId?`, `UserName?`, `UserEmail?`, `IpAddress?`, `UserAgent?`, `CorrelationId?`, `Source?`, `ParentEntityId?`, `ParentEntityType?`, `Dictionary<string, object>? ExtendedData`.
  - `FieldChange`: `string? OldValue`, `string? NewValue`.
  - `AuditTrailQueryParameters`: `EntityType?`, `EntityId?`, `UserId?`, `AuditAction? Action`, `FromDate?`, `ToDate?`, `Source?`, `CorrelationId?`, `SearchTerm?`, `Page = 1`, `PageSize = 50`, `OrderBy = "DateCreated"`, `OrderDescending = true`.
  - `AuditTrailExportParameters`: `required EntityType`, `DateTime FromDate`, `DateTime ToDate`, `ExportFormat Format = ExportFormat.Csv` (`enum ExportFormat { Csv, Json, Pdf }` — PDF can use existing `PDFsharp` + embedded Liberation Sans fonts in `Merchello.Core`).
- **Intended usage patterns:** entity history (`GetEntityHistoryAsync("Invoice", id)`), user activity window (`GetUserActivityAsync(userId, from, to)`), compliance export stream (`ExportAsync`), and multi-step flow grouping via shared `CorrelationId` (e.g., all entries in a checkout retrieved via `GetByCorrelationIdAsync`).

### `IAuditChangeDetector` (Singleton: `AuditChangeDetector`)

```csharp
public interface IAuditChangeDetector
{
    Dictionary<string, FieldChange> DetectChanges<T>(T original, T updated, params string[] includeFields);
    Dictionary<string, FieldChange> DetectChanges(object original, object updated, IEnumerable<string> fields);
}
[AttributeUsage(AttributeTargets.Property)]
public class NotAuditedAttribute : Attribute { }
```

- Inspects public instance properties; when `includeFields` is empty, automatically excludes properties with `[NotAudited]`, non-read/write properties, and non-string `IEnumerable` navigation/collection properties.
- Value serialization: `null → null`, `string → as-is`, `DateTime → "O"` (ISO 8601), `decimal → "F2"`, primitives/enums → `.ToString()`, complex objects → compact JSON (`WriteIndented = false`, `DefaultIgnoreCondition = WhenWritingNull`).

## Notification Handler & Event Coverage

**`AuditTrailHandler`** (`[NotificationHandlerPriority(2000)]` — runs after business logic, alongside `InvoiceTimelineHandler`/`FulfilmentTimelineHandler`, before email `2100` and webhooks `2200`; see [events-jobs-caching.md](../internal/events-jobs-caching.md) and [notification-system.md](../documentation/notifications/notification-system.md)):

- **Actor & request capture:**
  - User context: backoffice user `(Key, Name, Email)` with fallback `(null, "System", null)` (extensible to customer/API identity). **DI boundary note:** `IBackOfficeSecurityAccessor` is a web-layer dependency not referenced by `Merchello.Core` — define an `IAuditUserContext` interface in `Merchello.Core`, implement it in `Merchello` using `IBackOfficeSecurityAccessor`, and register it in `Startup.cs`.
  - IP & User-Agent via `IHttpContextAccessor` (`Connection.RemoteIpAddress`, `Request.Headers.UserAgent`).
  - Source classification from request path: null `HttpContext → "System"`, `/umbraco/backoffice` (or `/umbraco/api/`) → `"Backoffice"`, webhook endpoints (`/api/merchello/webhook` / `/webhooks/`) → `"Webhook"`, `/api/` → `"API"`, otherwise `"Storefront"`.
- **Error isolation:** Every `HandleAsync` wraps `LogAsync` in `try/catch`, logs warning with entity ID, and never rethrows.
- **Event payload details & drift notes:**
  - `OrderStatusChangedNotification`: `EntityType="Order"`, `Action=StatusChanged`, `FieldName="Status"`, `OldValue`/`NewValue`, `ParentEntityType="Invoice"`, `ParentEntityId=Order.InvoiceId`, `ExtendedData["Reason"]`. *(Codebase note: `Order` has no `OrderNumber` property — resolve `EntityReference` from `Order.Invoice?.InvoiceNumber` or order ID.)*
  - `PaymentCreatedNotification`: `EntityType="Payment"`, `Action=PaymentReceived`, `ParentEntityType="Invoice"`, `ParentEntityId=payment.InvoiceId`, `ExtendedData` carries `Amount`, `Currency`, `PaymentMethod`, `TransactionId`. *(Codebase note: use `payment.PaymentProviderAlias ?? payment.PaymentMethod` instead of draft `PaymentMethodType`.)*

| Domain | Audited Events | Target Notifications (`Startup.cs` Registrations) |
| --- | --- | --- |
| **Order** | Created, StatusChanged, Cancelled | `OrderCreatedNotification`, `OrderStatusChangedNotification` |
| **Invoice** | Created, Updated, Cancelled, Deleted | `InvoiceSavedNotification`, `InvoiceCancelledNotification`, `InvoiceDeletedNotification`* |
| **Payment** | Created (received), Refunded | `PaymentCreatedNotification`, `PaymentRefundedNotification` |
| **Shipment** | Created, Updated, Shipped | `ShipmentCreatedNotification`, `ShipmentSavedNotification`, `ShipmentStatusChangedNotification`* |
| **Product** | Created, Updated, Deleted, PriceChanged | `ProductCreatedNotification`*, `ProductSavedNotification`, `ProductDeletedNotification` |
| **Customer** | Created, Updated, Deleted | `CustomerCreatedNotification`*, `CustomerSavedNotification`, `CustomerDeletedNotification` |
| **Inventory** | StockAdjusted, Reserved, Allocated, Released | `StockAdjustedNotification`, `StockReservedNotification`, `StockAllocatedNotification`, `StockReleasedNotification`* |
| **Discount** | Created, Updated, Deleted, Applied, Removed | `DiscountCreatedNotification`*, `DiscountSavedNotification`, `DiscountDeletedNotification`, `DiscountCodeAppliedNotification`*, `DiscountCodeRemovedNotification`* |

*\*Notification already exists in `Merchello.Core/Notifications/` and closes gaps between the draft `Startup.cs` snippet (17 registrations) and the audited-events summary.*

## DTOs, API Endpoints & Retention Job

### DTOs & Mapping (`Merchello.Core/Auditing/Dtos/` & `Mapping/AuditTrailMappingExtensions.cs`)
- `AuditTrailEntryDto`: `Id`, `EntityType`, `EntityId`, `EntityReference`, `Action` (`string`), `ActionCode` (`int`), `ActionDescription`, `FieldName`, `OldValue`, `NewValue`, `Changes` (`Dictionary<string, FieldChangeDto>?`, deserialized from `ChangesJson`), `UserId`, `UserName`, `UserEmail`, `IpAddress`, `Source`, `DateCreated`, `CorrelationId`, `ParentEntityId`, `ParentEntityType`.
- `FieldChangeDto`: `OldValue`, `NewValue`.
- `AuditTrailEntryListItemDto`: `Id`, `EntityType`, `EntityId`, `EntityReference`, `Action`, `ActionDescription`, `UserName`, `Source`, `DateCreated`.
- `AuditTrailPageDto`: `Items` (`List<AuditTrailEntryListItemDto>`), `TotalCount`, `Page`, `PageSize`, `TotalPages`.
- `AuditTrailMappingExtensions`: `ToDto(this AuditTrailEntry)` and `ToListItemDto(this AuditTrailEntry)`.

### API Endpoints (`AuditTrailApiController`)

| Method | Relative Route | Input | Response |
| --- | --- | --- | --- |
| `GET` | `/` | `[FromQuery] AuditTrailQueryParameters` | `AuditTrailPageDto` *(map from `PaginatedList<AuditTrailEntry>` — do not leak entities)* |
| `GET` | `/entity/{entityType}/{entityId:guid}` | Route params | `IEnumerable<AuditTrailEntryDto>` |
| `GET` | `/user/{userId:guid}` | Route + `[FromQuery] from, to` | `IEnumerable<AuditTrailEntryDto>` |
| `GET` | `/correlation/{correlationId:guid}` | Route param | `IEnumerable<AuditTrailEntryDto>` |
| `POST` | `/export` | `[FromBody] AuditTrailExportParameters` | File `audit-trail-{yyyy-MM-dd}.{csv\|json\|pdf}` (`text/csv`, `application/json`, `application/pdf`, fallback `application/octet-stream`) |

- **Route & auth alignment:** Draft used `[Route("api/merchello/audit")]`, `[Authorize(Policy = "MerchelloAdmin")]`, `: Controller`. Align with `MerchelloApiControllerBase` (`/umbraco/api/v1/audit/...`, `[MapToApi(Constants.ApiName)]`) and define/apply an admin-level authorization policy (restricting audit access beyond general section access if required). See [services-and-apis.md](../internal/services-and-apis.md) and [backoffice-ui.md](../internal/backoffice-ui.md).

### Retention & Cleanup (`AuditTrailCleanupJob`)
- Daily background job; skips when `RetentionDays <= 0`; computes `cutoff = DateTime.UtcNow.AddDays(-RetentionDays)`, deletes `DateCreated < cutoff` via `ExecuteDeleteAsync(ct)`, and logs info when `deleted > 0`.
- **Runtime alignment (mandatory):** Draft referenced `IRecurringBackgroundJob` (not present in codebase) and direct `DbContext` resolution. Implement as `BackgroundService` using `IServiceScopeFactory` + `IEFCoreScopeProvider<MerchelloDbContext>` gated by `HostedServiceRuntimeGate` (`RunIsolatedAsync`, `WaitForRunLevelAsync`, `ExecuteWithSqliteLockRetryAsync`). See [events-jobs-caching.md](../internal/events-jobs-caching.md).

## Target Layout, Rollout & Compliance

**Folder layout (one public type per file):**
- `Merchello.Core/Auditing/`: `Models/` (*existing* `AuditTrailEntry.cs`, `AuditAction.cs`; new `FieldChange.cs`, `ExportFormat.cs`, `NotAuditedAttribute.cs`), `Dtos/` (`AuditTrailEntryDto.cs`, `AuditTrailEntryListItemDto.cs`, `AuditTrailPageDto.cs`, `FieldChangeDto.cs`), `Factories/AuditTrailEntryFactory.cs`, `Services/Interfaces/` (`IAuditTrailService.cs`, `IAuditChangeDetector.cs`, `IAuditUserContext.cs`), `Services/Parameters/` (`LogAuditEntryParameters.cs`, `AuditTrailQueryParameters.cs`, `AuditTrailExportParameters.cs`), `Services/` (`AuditTrailService.cs`, `AuditChangeDetector.cs`, `AuditTrailCleanupJob.cs`), `Mapping/` (*existing* `AuditTrailEntryDbMapping.cs`; new `AuditTrailMappingExtensions.cs`), `AuditTrailOptions.cs`.
- `Merchello.Core/Notifications/Handlers/AuditTrailHandler.cs`, `Merchello/Controllers/AuditTrailApiController.cs`, `Merchello/Services/AuditUserContext.cs`, `Merchello/Startup.cs` (options binding, singleton factory/detector, scoped service/user-context, hosted cleanup job, notification handlers), `Merchello/Client/src/audit/...`.

**Implementation phases:**
1. Core service, factory, options, change detector, `AuditTrailHandler` for Order / Invoice / Payment *(Medium)*.
2. Product, Customer, Inventory, Shipment, and Discount handlers *(Medium)*.
3. API endpoints (`AuditTrailApiController`) and Umbraco v17 backoffice UI *(Medium)*.
4. Compliance export (CSV/JSON/PDF) and `AuditTrailCleanupJob` *(Low)*.
5. Advanced filtering/search and cross-operation correlation tracking *(Low)*.

**Compliance mapping:**
- **PCI-DSS 10.2:** Payment events logged with actor, UTC timestamp, action, and transaction metadata.
- **SOX:** Append-only immutable table, configurable multi-year retention (default ~7 years), compliance exports.
- **GDPR Art. 30:** Processing activities and user actions recorded across customer/order domains.
- **GDPR Art. 17:** Sensitive fields automatically redacted on write (`[REDACTED]`); retention limits enforced via cleanup job.

**Docs to update on implementation:** [services-and-apis.md](../internal/services-and-apis.md) (`IAuditTrailService`, `IAuditChangeDetector`, `AuditTrailEntryFactory`, `AuditTrailApiController`), [events-jobs-caching.md](../internal/events-jobs-caching.md) (`AuditTrailHandler` at priority `2000`, `AuditTrailCleanupJob`), and [planned-features.md](../documentation/planned/planned-features.md).
