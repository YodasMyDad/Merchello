# Returns / RMA System Blueprint (`4.x`)

Self-service & staff Return Merchandise Authorization (RMA) workflow for requesting, receiving, inspecting, restocking, and settling refunds, exchanges, or store credit.
See [architecture.md](../internal/architecture.md), [ef-core-and-migrations.md](../internal/ef-core-and-migrations.md), [backoffice-ui.md](../internal/backoffice-ui.md), and [security-mcp-and-integrations.md](../internal/subsystems/security-mcp-and-integrations.md).

## 1. Status, Existing Scaffolding & Required Deltas

- **Already in codebase:**
  - Entities, enums & mappings in `src/Merchello.Core/Returns/{Models,Mapping}/` (`Return`, `ReturnLineItem`, `ReturnReason`, `ReturnStatus`, `ReturnType`, `ReturnLineItemCondition`; tables `merchelloReturns`, `merchelloReturnLineItems`, `merchelloReturnReasons` live in both SQLite & SQL Server migrations).
  - Customer/GDPR/Merge/GiftCard hooks **already wired**: `CustomerService.DeleteAsync` blocks hard-delete when returns exist; `CustomerPrivacyService` includes `Returns` in privacy summary, DSAR export, and step-18 erasure scrubbing; `CustomerMergeService` re-points `Return.CustomerId`; `IGiftCardService.RefundToGiftCardAsync` & `GiftCardTransaction.ReturnId` are **shipped (`P2`)**; `CustomerAccountApiController` is **shipped (`P2`)**.
- **Unbuilt:** `ReturnFactory`, `ReturnEligibility`, RORO parameters, `IReturnService`/`ReturnService`, 12 notifications, email/webhook/Automate/AI hooks, DTOs, `ReturnsApiController`, storefront account endpoints, Backoffice Lit UI, default `ReturnReason` seeding, tests.
- **Required Schema Migration Delta (SQLite + SQL Server via `.\scripts\add-migration.ps1`):**
  1. **Multi-Store (`P3`):** `merchelloReturns` currently lacks `StoreId` and has a global unique index on `RmaNumber`. Add nullable `StoreId` (`Guid?`, indexed) and replace the global `RmaNumber` unique index with **paired filtered unique indexes** (`WHERE [StoreId] IS NULL` and `(StoreId, RmaNumber) WHERE [StoreId] IS NOT NULL`). Scope all queries via `IStoreContext`.
  2. **Schema drift note:** `ReturnLineItem` stores `OriginalLineItemId` (no FK/nav to `LineItem`), and `Return.CustomerId`/`GiftCardId` + `ReturnLineItem.ProductId`/`WarehouseId` currently have no FK constraints — keep or add FKs deliberately in the additive migration.

## 2. Lifecycle & Service Contract

- **State machine (`ReturnStatus`):** `Requested (10)` → `Pending (20)` → `Approved (30)` | `Rejected (40)` → `InTransit (50)` (carrier/tracking) → `Received (60)` (`QuantityReceived`, `Condition`, `ShouldRestock`, `DateReceived`) → `Processing (70)` → `Completed (80)` (`RestockingFee`, refund/store-credit/exchange, `RefundPaymentId`/`GiftCardId`, `DateCompleted`); `Cancelled (90)` permitted before `Completed` with reason.
- **Factory (`ReturnFactory`, Singleton):** Constructs all `Return`, `ReturnLineItem`, `ReturnReason` entities.
- **`IReturnService` (`src/Merchello.Core/Returns/Services/Interfaces/IReturnService.cs`, RORO params, `CancellationToken`):**
  - **Mutations (`CrudResult<T>`):** `CreateReturnRequestAsync`, `ApproveReturnAsync`, `RejectReturnAsync`, `ReceiveReturnAsync`, `ProcessRefundAsync`, `RestockItemsAsync`, `CancelReturnAsync`, `CreateReturnReasonAsync`, `UpdateReturnReasonAsync`, `DeleteReturnReasonAsync`.
  - **Queries / Helpers:** `GetReturnAsync`, `GetReturnByRmaNumberAsync`, `GetReturnsForInvoiceAsync`, `GetReturnsForCustomerAsync`, `QueryReturnsAsync(ReturnQueryParameters)`, `GetReturnReasonsAsync`, `CanReturnLineItemAsync`, `GetReturnEligibilityAsync`, `GenerateRmaNumber()`.

## 3. Notifications (`src/Merchello.Core/Notifications/Return/`)

Six cancelable (`MerchelloCancelableNotification<Return>`) / non-cancelable (`MerchelloNotification`) pairs:
- `ReturnRequesting` / `ReturnRequested`
- `ReturnApproving` / `ReturnApproved`
- `ReturnRejecting` / `ReturnRejected`
- `ReturnReceiving` / `ReturnReceived`
- `ReturnRefunding` / `ReturnRefunded`
- `ReturnStatusChanging` / `ReturnStatusChanged`

Wire into `EmailTopicRegistry`, `WebhookTopicRegistry`, `Merchello.Automate`, and `Merchello.AI` (incremental, non-breaking).

## 4. API Contracts, RBAC & DTOs

- **DTOs (`src/Merchello.Core/Returns/Dtos/`, one public type per file):** `ReturnDto`, `ReturnDetailDto`, `ReturnListItemDto` (backend `statusLabel`/`statusCssClass`), **`ReturnPageDto : PaginatedList<ReturnListItemDto>`** (never return closed generic `PaginatedList<T>`), `ReturnReasonDto`, `CreateReturnRequestDto`, `CreateReturnLineItemDto`, `ApproveReturnDto`, `RejectReturnDto`, `ReceiveReturnDto`, `ProcessRefundDto`, `CreateReturnReasonDto`, `UpdateReturnReasonDto`.
- **Backoffice (`ReturnsApiController` : `MerchelloApiControllerBase`, `/umbraco/api/v1`):**
  - Enforces `MerchelloAuthorizationPolicies.SectionAccessMerchello` + explicit per-action granular policies (`OrdersRead` on GETs, `OrdersWrite` on create/approve/reject/receive/restock/cancel, `PaymentsRefund` + `IRefundAuthorizationService` store-currency refund cap & anti-split check on `/refund`, `SettingsWrite` on `/return-reasons` writes) passing `BackofficeControllerAuthorizationCoverageTests`.
  - Routes: `GET /returns`, `GET /returns/{id}`, `GET /returns/by-rma/{rmaNumber}`, `GET|POST /invoices/{invoiceId}/returns`, `POST /returns/{id}/{approve,reject,receive,refund,restock,cancel}`, `GET|POST /return-reasons`, `PUT|DELETE /return-reasons/{id}`.
- **Storefront Self-Service (`CustomerAccountApiController`, `/api/merchello/account/returns*`):**
  - Plugs directly into shipped `CustomerAccountApiController` (explicit member auth returning JSON `401`, `IsAnonymized == false`, strict `invoice.CustomerId == customer.Id` ownership check). Never relax auth on `ReturnsApiController`.

## 5. Integration Invariants

1. **Refunds & Multi-Currency:** Validate ceilings via `IPaymentService.PreviewRefundAsync()`, execute via `ProcessRefundAsync()` (or `RecordManualRefundAsync()`) with deterministic `IdempotencyKey` (`return-refund-{returnId}`), enforce `IRefundAuthorizationService` caps, honor `Invoice.PricesIncludeTax` gross refund math, refund in `Invoice.CurrencyCode` (never display amounts), and compute `RefundAmountInStoreCurrency` using locked `Invoice.PricingExchangeRate`. Prevent double-refunding via `RefundPaymentId == null && GiftCardId == null`.
2. **Store Credit (`IGiftCardService` — already shipped):** For `ReturnType.StoreCredit`, call `IGiftCardService.RefundToGiftCardAsync` (issues `GiftCardType.StoreCredit`, links `Return.GiftCardId` and `GiftCardTransaction.ReturnId`).
3. **Inventory & Bundles (`IInventoryService`):** For `ShouldRestock == true` and resellable condition (`New`/`LikeNew`/`Used`), call `ReverseAllocationAsync(productId, warehouseId, qty)` (logs `InventoryMovement`; explodes `ExplodeComponents` bundle components cleanly; guards `qty <= QuantityReceived - QuantityRestocked`).
4. **Validation & Persistence:** Enforce `ReturnReason.RequiresCustomerComment`; disallow hard-deleting referenced reasons (`Restrict`; toggle `IsActive = false`); enforce strict state transitions (no refund before `Received`, no cancel after `Completed`); handle `RmaNumber` collisions via `DbUpdateException`.

## 6. Backoffice UI & Implementation Order

- **UI (`src/Merchello/Client/src/returns/`):** Follow [backoffice-ui.md](../internal/backoffice-ui.md) (`uui-table`, `MerchelloPermissionsController`, `formatCurrency`, `statusLabel`/`statusCssClass`): `returns-list`, `return-detail`, `return-timeline`, `return-line-items`, modals (`approve`, `reject`, `receive`, `process-refund`), `returns-workspace.context.ts`, return-reasons settings tab.
- **Order:** (1) Additive `StoreId` + filtered `RmaNumber` migration → (2) `ReturnFactory`, `IReturnService`/`ReturnService` → (3) 12 notifications + email/webhook/Automate/AI hooks → (4) DTOs, validators, `ReturnsApiController` & `CustomerAccountApiController` routes → (5) Unit/integration tests → (6) Backoffice UI & Account Portal returns tab.
