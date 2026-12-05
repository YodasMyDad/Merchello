# Returns / RMA System Blueprint

Return Merchandise Authorization (RMA) subsystem enabling customers to request returns and backoffice staff to review, receive, inspect, restock, and settle refunds, exchanges, or store credit.

See also: [Refunds](../documentation/payments/refunds.md), [Inventory & Stock](../documentation/products/inventory-and-stock.md), [Notification System](../documentation/notifications/notification-system.md), [Planned Features](../documentation/planned/planned-features.md), [Architecture](../internal/architecture.md), [EF Core & Migrations](../internal/ef-core-and-migrations.md), [Backoffice UI](../internal/backoffice-ui.md).

## Status & Existing Scaffolding

**Status:** Database schema, entity models, enums, EF mappings, and migrations already exist; **no factory, service, notifications, DTOs, API controller, seeding, tests, or UI have been built yet.**

| Layer | Existing in Codebase | Unbuilt / Remaining |
| --- | --- | --- |
| Entities & enums | `src/Merchello.Core/Returns/Models/`: `Return.cs`, `ReturnLineItem.cs`, `ReturnReason.cs`, `ReturnStatus.cs`, `ReturnType.cs`, `ReturnLineItemCondition.cs` | `ReturnEligibility` model, RORO parameter records |
| EF mappings | `src/Merchello.Core/Returns/Mapping/`: `ReturnDbMapping.cs`, `ReturnLineItemDbMapping.cs`, `ReturnReasonDbMapping.cs` (split into 3 files, not 1) | Optional migration only if adding FKs/columns (see drift notes below) |
| DbContext & migrations | `MerchelloDbContext` exposes `Returns`, `ReturnLineItems`, `ReturnReasons`; tables created in both `Merchello.Core.Sqlite` (`20260220140323_Initial`) and `Merchello.Core.SqlServer` (`20260220140327_Initial`) | Default `ReturnReason` seed data (none in `DbSeeder.cs`) |
| Core logic & events | `IPaymentService` refund APIs & `IInventoryService.ReverseAllocationAsync()` exist; `GiftCardTransaction.ReturnId` column exists | `ReturnFactory`, `IReturnService` / `ReturnService`, DI wiring, 12 `Notifications/Return/*` types, email/webhook topics |
| API & UI | None | DTOs, `ReturnsApiController`, storefront customer return endpoints, `src/Merchello/Client/src/returns/` Lit UI, backoffice tree/nav, unit & integration tests |

**Schema drift note:** The original proposal listed `LineItem? OriginalLineItem` on `ReturnLineItem`, whereas the scaffolded entity only stores `Guid OriginalLineItemId` (no navigation or FK to `merchelloLineItems`). Likewise, `Return.CustomerId`, `Return.GiftCardId`, `ReturnLineItem.ProductId`, and `ReturnLineItem.WarehouseId` have no FK constraints in the current mappings.

## Feature Scope & Gap Summary

Covers end-to-end RMA capabilities currently missing from Merchello: customer return requests, configurable return reasons, return shipment tracking, item receipt & condition grading, inventory restocking, exchanges, and store credit issuance (extending existing `IPaymentService` refund capabilities).

## Data Model & Existing Schema

All three tables are already provisioned via EF Core migrations (`decimal(18,4)` for money, sequential `Guid` PKs via `GuidExtensions.NewSequentialGuid`).

### `merchelloReturns` (`Return`)

| Column | Type / Constraints | Purpose / Relationships |
| --- | --- | --- |
| `Id` | `Guid` PK | Sequential GUID |
| `InvoiceId` | `Guid`, indexed, FK → `merchelloInvoices` (`Restrict`) | Source invoice (`virtual Invoice? Invoice`) |
| `OrderId` | `Guid?`, indexed, FK → `merchelloOrders` (`Restrict`) | Specific warehouse order (`virtual Order? Order`) |
| `CustomerId` | `Guid`, indexed | Requesting customer (no FK currently) |
| `RmaNumber` | `string(50)`, req, **unique index** | Human-readable RMA code (e.g. `RMA-0001`) |
| `Status` | `ReturnStatus` (`int`), default `Requested`, indexed | Current workflow state |
| `ReturnType` | `ReturnType` (`int`), default `Refund` | `Refund`, `Exchange`, or `StoreCredit` |
| `CustomerNotes` / `StaffNotes` | `string(2000)` / `string?(2000)` | Request notes & internal staff notes |
| `ApprovedBy` / `RejectionReason` | `string?(255)` / `string?(1000)` | Reviewer attribution & rejection explanation |
| `TrackingNumber` / `Carrier` | `string?(200)` / `string?(200)` | Inbound return shipment tracking |
| `RefundAmount` / `RestockingFee` | `decimal(18,4)` | Presentment-currency refund total & deducted fee |
| `CurrencyCode` / `RefundAmountInStoreCurrency` | `string(3)` req (default `"USD"`) / `decimal?(18,4)` | Invoice currency & locked store-currency equivalent |
| `RefundPaymentId` | `Guid?`, indexed, FK → `merchelloPayments` (`SetNull`) | Linked refund payment (`virtual Payment? RefundPayment`) |
| `GiftCardId` | `Guid?` | Linked store-credit gift card (when `ReturnType.StoreCredit`) |
| `DateRequested`, `DateApproved?`, `DateRejected?`, `DateReceived?`, `DateCompleted?`, `DateCreated`, `DateUpdated` | `DateTime` / `DateTime?` (UTC) | Lifecycle & audit timestamps |
| `ExtendedData` | `Dictionary<string, object>` (JSON column) | Extensible metadata (`ToJsonConversion(null)`) |

Navigation: `virtual ICollection<ReturnLineItem>? LineItems`.

### `merchelloReturnLineItems` (`ReturnLineItem`)

| Column | Type / Constraints | Purpose / Relationships |
| --- | --- | --- |
| `Id` | `Guid` PK | Sequential GUID |
| `ReturnId` | `Guid`, indexed, FK → `merchelloReturns` (`Cascade`) | Parent return (`virtual Return? Return`) |
| `OriginalLineItemId` | `Guid` | Original order `LineItem.Id` |
| `ProductId` / `WarehouseId` | `Guid?` / `Guid?` | Product & destination warehouse for restocking |
| `Sku` / `Name` | `string?(100)` / `string?(500)` | Line item snapshot at request time |
| `QuantityRequested` / `QuantityReceived` / `QuantityRestocked` | `int` | Requested, physically received, and restocked counts |
| `UnitPrice` / `RefundAmount` | `decimal(18,4)` | Snapshot unit price & line-level refund total |
| `ReturnReasonId` | `Guid`, indexed, FK → `merchelloReturnReasons` (`Restrict`) | Selected reason (`virtual ReturnReason? ReturnReason`) |
| `CustomerComments` | `string?(2000)` | Line-specific customer explanation |
| `Condition` | `ReturnLineItemCondition` (`int`), default `Unknown` | Inspected condition on receipt |
| `ShouldRestock` | `bool`, default `true` | Whether line item is eligible to return to stock |
| `DateCreated` | `DateTime` (UTC) | Record creation timestamp |

### `merchelloReturnReasons` (`ReturnReason`)

Columns: `Id` (`Guid` PK), `Name` (`string(200)` req), `Description` (`string?(1000)`), `RequiresCustomerComment` (`bool`), `IsActive` (`bool`, default `true`), `SortOrder` (`int`), `DateCreated` (`DateTime` UTC).

### Enums

- **`ReturnStatus`:** `Requested = 10` (submitted) → `Pending = 20` (staff review) → `Approved = 30` (awaiting return shipment) | `Rejected = 40` → `InTransit = 50` (shipping back) → `Received = 60` (at warehouse) → `Processing = 70` (refund/exchange in progress) → `Completed = 80` | `Cancelled = 90`.
- **`ReturnType`:** `Refund = 1`, `Exchange = 2`, `StoreCredit = 3`.
- **`ReturnLineItemCondition`:** `Unknown = 0`, `New = 1` (unopened, resellable), `LikeNew = 2` (opened, unused), `Used = 3` (good condition), `Damaged = 4` (not resellable), `Defective = 5` (manufacturing defect).

## Workflow & Service Architecture

### Lifecycle Flow

1. **Request (`Requested` → `Pending`):** Validate eligibility, quantities, and required comments; generate unique `RmaNumber`.
2. **Review (`Approved` or `Rejected`):** Record `ApprovedBy`/`DateApproved` or `RejectionReason`/`DateRejected`.
3. **Return Transit (`InTransit`):** Capture inbound `Carrier` and `TrackingNumber`.
4. **Receipt (`Received`):** Record `QuantityReceived`, inspect `Condition`, set `ShouldRestock` per line, stamp `DateReceived`.
5. **Settlement (`Processing` → `Completed`):** Deduct `RestockingFee`, execute refund (`IPaymentService`), store credit (`IGiftCardService`), or exchange flow, link `RefundPaymentId`/`GiftCardId`, stamp `DateCompleted`.
6. **Restocking (optional post-receipt):** Restore inventory for eligible lines and increment `QuantityRestocked`.
7. **Cancellation (`Cancelled`):** Permitted prior to completion with required reason.

### Factory & `IReturnService` Contract

Create `src/Merchello.Core/Returns/Factories/ReturnFactory.cs` for all `Return`, `ReturnLineItem`, and `ReturnReason` instantiation (never `new` entities directly in services). Register `IReturnService` / `ReturnService` via constructor DI using `IEFCoreScopeProvider<MerchelloDbContext>`.

Location: `src/Merchello.Core/Returns/Services/Interfaces/IReturnService.cs` (RORO parameter models in `Services/Parameters/`, `CancellationToken` on every async method):

```csharp
// Lifecycle mutations
Task<CrudResult<Return>> CreateReturnRequestAsync(CreateReturnRequestParameters parameters, CancellationToken ct = default);
Task<CrudResult<Return>> ApproveReturnAsync(ApproveReturnParameters parameters, CancellationToken ct = default);
Task<CrudResult<Return>> RejectReturnAsync(RejectReturnParameters parameters, CancellationToken ct = default);
Task<CrudResult<Return>> ReceiveReturnAsync(ReceiveReturnParameters parameters, CancellationToken ct = default);
Task<CrudResult<Return>> ProcessRefundAsync(ProcessReturnRefundParameters parameters, CancellationToken ct = default);
Task<CrudResult<bool>> RestockItemsAsync(RestockReturnItemsParameters parameters, CancellationToken ct = default);
Task<CrudResult<Return>> CancelReturnAsync(Guid returnId, string reason, CancellationToken ct = default);

// Queries
Task<Return?> GetReturnAsync(Guid returnId, CancellationToken ct = default);
Task<Return?> GetReturnByRmaNumberAsync(string rmaNumber, CancellationToken ct = default);
Task<IEnumerable<Return>> GetReturnsForInvoiceAsync(Guid invoiceId, CancellationToken ct = default);
Task<IEnumerable<Return>> GetReturnsForCustomerAsync(Guid customerId, CancellationToken ct = default);
Task<PaginatedList<Return>> QueryReturnsAsync(ReturnQueryParameters parameters, CancellationToken ct = default);

// Return reasons CRUD
Task<IEnumerable<ReturnReason>> GetReturnReasonsAsync(CancellationToken ct = default);
Task<CrudResult<ReturnReason>> CreateReturnReasonAsync(CreateReturnReasonParameters parameters, CancellationToken ct = default);
Task<CrudResult<ReturnReason>> UpdateReturnReasonAsync(UpdateReturnReasonParameters parameters, CancellationToken ct = default);
Task<CrudResult<bool>> DeleteReturnReasonAsync(Guid reasonId, CancellationToken ct = default);

// Eligibility & utility
Task<bool> CanReturnLineItemAsync(Guid lineItemId, CancellationToken ct = default);
Task<ReturnEligibility> GetReturnEligibilityAsync(Guid invoiceId, CancellationToken ct = default);
string GenerateRmaNumber();
```

## Notifications

Location: `src/Merchello.Core/Notifications/Return/`. All cancelable "Before" events inherit `MerchelloCancelableNotification<Return>`; "After" events inherit `MerchelloNotification` (standard `[NotificationHandlerPriority]` tiers apply; side-effect handlers catch/log without rethrowing).

| Before (Cancelable) | After (Non-Cancelable) | Trigger |
| --- | --- | --- |
| `ReturnRequestingNotification` | `ReturnRequestedNotification` | Customer/staff submits return request |
| `ReturnApprovingNotification` | `ReturnApprovedNotification` | Staff approves return |
| `ReturnRejectingNotification` | `ReturnRejectedNotification` | Staff rejects return |
| `ReturnReceivingNotification` | `ReturnReceivedNotification` | Warehouse records received items |
| `ReturnRefundingNotification` | `ReturnRefundedNotification` | Refund/settlement processed |
| `ReturnStatusChangingNotification` | `ReturnStatusChangedNotification` | Any `ReturnStatus` transition |

## API Contract & DTOs

### DTOs (`src/Merchello.Core/Returns/Dtos/`, one public type per file)

- **Read models:** `ReturnDto` (summary/API response), `ReturnDetailDto` (full return with line items), `ReturnListItemDto` (table row; include backend-computed `statusLabel` / `statusCssClass`), `ReturnReasonDto`.
- **Write models:** `CreateReturnRequestDto` (`InvoiceId`, `OrderId?`, `List<CreateReturnLineItemDto> LineItems`, `CustomerNotes?`, `ReturnType = Refund`), `CreateReturnLineItemDto` (`LineItemId`, `Quantity`, `ReturnReasonId`, `Comments?`), `ApproveReturnDto` (approval + staff notes), `RejectReturnDto` (rejection reason), `ReceiveReturnDto` (received quantities, conditions, restock flags), `ProcessRefundDto` (refund execution/restocking fee), plus `CreateReturnReasonDto` / `UpdateReturnReasonDto` for reason management.

### Backoffice Endpoints (`src/Merchello/Controllers/ReturnsApiController.cs`)

Inherits `MerchelloApiControllerBase` (`/umbraco/api/v1/`, Umbraco backoffice `SectionAccessContent` authorization, HTTP orchestration only — no business logic or `DbContext`).

| Method | Route | Operation |
| --- | --- | --- |
| `GET` | `/returns` | Paginated query of returns |
| `GET` | `/returns/{id}` | Return detail with line items |
| `GET` | `/returns/by-rma/{rmaNumber}` | Lookup return by RMA number |
| `GET` | `/invoices/{invoiceId}/returns` | List returns for an invoice |
| `POST` | `/invoices/{invoiceId}/returns` | Create return request |
| `POST` | `/returns/{id}/approve` | Approve return |
| `POST` | `/returns/{id}/reject` | Reject return |
| `POST` | `/returns/{id}/receive` | Mark items received & graded |
| `POST` | `/returns/{id}/refund` | Process refund / settlement |
| `POST` | `/returns/{id}/restock` | Restock eligible received items |
| `POST` | `/returns/{id}/cancel` | Cancel return |
| `GET` / `POST` | `/return-reasons` | List or create return reasons |
| `PUT` / `DELETE` | `/return-reasons/{id}` | Update or delete a return reason |

> **Storefront note:** Customer self-service return creation and tracking (via the planned Customer Account Portal) require separate member-authenticated storefront endpoints that verify the authenticated customer owns `InvoiceId`; do not relax backoffice auth on `ReturnsApiController`.

## Integration Points & Invariants

1. **`IInvoiceService`:** Verify invoice/order/line-item existence, compute returnable quantities (`originalQty - priorActiveReturnQty`), and surface return links on invoice detail views.
2. **`IPaymentService`:** Use `PreviewRefundAsync()` to enforce refundable ceilings, `ProcessRefundAsync()` (or `RecordManualRefundAsync()` for offline refunds) with a deterministic `IdempotencyKey` (e.g. `return-refund-{returnId}`), store `Return.RefundPaymentId`, and rely solely on `CalculatePaymentStatus()` for invoice payment state.
3. **`IInventoryService`:** For lines with `ShouldRestock == true` and resellable condition (`New`/`LikeNew`/`Used`), call `ReverseAllocationAsync(productId, warehouseId, quantityToRestock)` (adds back to `Stock` without altering `ReservedStock`; skips untracked items). Guard against restocking more than `QuantityReceived - QuantityRestocked`.
4. **`IGiftCardService` (planned dependency):** For `ReturnType.StoreCredit`, issue a `GiftCardType.StoreCredit` card and record both `Return.GiftCardId` and `GiftCardTransaction.ReturnId` (column already scaffolded). Gate store-credit settlement cleanly until Gift Cards services ship.
5. **Multi-currency & money math:** Set `Return.CurrencyCode` to the invoice currency, never refund from display-currency amounts, and compute `RefundAmountInStoreCurrency` from the invoice's locked `PricingExchangeRate` for reporting.
6. **Validation, concurrency & persistence guards:**
   - Enforce `ReturnReason.RequiresCustomerComment` on request creation; reject hard-deleting reasons referenced by `ReturnLineItem` (`DeleteBehavior.Restrict` — deactivate via `IsActive = false` instead).
   - Enforce strict state transitions (e.g., disallow refund before `Received`, disallow cancel after `Completed`) and prevent double-refunding via `RefundPaymentId == null` / `GiftCardId == null` checks.
   - Rely on `EFCoreScope` transactions + `DbUpdateException` handling on `RmaNumber` unique index (never call `BeginTransactionAsync()` inside `ExecuteWithContextAsync()`).
   - Always call `.UnwrapJsonElement()` when reading values from `Return.ExtendedData`, and avoid EF `Min()`/`Max()` inside SQLite `Select` projections.

## Backoffice UI (`src/Merchello/Client/src/returns/`)

Built with Umbraco v17 Lit + UUI primitives (`umb-property`, typed modals, backend `statusLabel`/`statusCssClass`, `formatCurrency` — never `.toFixed()`):

- `components/`: `returns-list.element.ts`, `return-detail.element.ts`, `return-timeline.element.ts`, `return-line-items.element.ts`
- `modals/`: `approve-return-modal.element.ts`, `reject-return-modal.element.ts`, `receive-return-modal.element.ts`, `process-refund-modal.element.ts`
- `contexts/`: `returns-workspace.context.ts` · `types/`: `returns.types.ts` · `manifest.ts` (register workspace, modals, and backoffice navigation entry; include return-reasons management UI)

## Remaining Implementation Order

1. `ReturnFactory`, `ReturnEligibility`, and `Services/Parameters/*` RORO records.
2. `IReturnService` / `ReturnService` + DI registration.
3. `Notifications/Return/*` (12 events) + email/webhook topic registrations.
4. `Dtos/*`, FluentValidation validators, and `ReturnsApiController` (plus storefront portal endpoints when Customer Portal is built).
5. Unit & integration tests (`xUnit`, `Moq`, `Shouldly`) covering eligibility, partial returns, restocking, refund idempotency, and state transitions.
6. Backoffice Lit UI (`Client/src/returns/*`) and navigation manifest.
