# Gift Cards System

Complete gift card and store credit architecture covering gift card product purchases, digital email delivery, physical cards, balance ledger tracking, partial redemption, split payments, and return-to-store-credit refunds.

Related docs: [Architecture](../internal/architecture.md) · [Checkout & Payments](../internal/subsystems/checkout-and-payments.md) · [Events & Jobs](../internal/events-jobs-caching.md) · [EF Core & Migrations](../internal/ef-core-and-migrations.md) · [Backoffice UI](../internal/backoffice-ui.md) · [Planned Features](../documentation/planned/planned-features.md)

## Status & Existing Scaffolding

**Status:** Unimplemented beyond persistence scaffolding. Database schema, EF mappings, and entity/enum models exist; all runtime layers remain unbuilt.

| Layer | Exists in `src/` Today | Unbuilt |
| --- | --- | --- |
| Entities & Enums | `src/Merchello.Core/GiftCards/Models/`: `GiftCard`, `GiftCardTransaction`, `GiftCardType`, `GiftCardStatus`, `GiftCardTransactionType` | `LineItemType.GiftCard`, parameter/result models |
| Persistence | `src/Merchello.Core/GiftCards/Mapping/`: `GiftCardDbMapping` (`merchelloGiftCards`), `GiftCardTransactionDbMapping` (`merchelloGiftCardTransactions`); `MerchelloDbContext.GiftCards` & `GiftCardTransactions`; tables/FKs/indexes in SQLite (`20260220140323_Initial`) & SQL Server (`20260220140327_Initial`) | Optional migration if adding concurrency token or hashed-PIN column width |
| Cross-Feature Links | `Return.GiftCardId` & `ReturnType.StoreCredit = 3` in `src/Merchello.Core/Returns/Models/` | `IReturnService` store-credit issuance; basket/checkout gift-card state |
| Services & Factory | None | `GiftCardFactory`, `IGiftCardService` + implementation, DTOs, DI registration |
| Payment & Checkout | None | `GiftCardPaymentProvider`, `PaymentProviderMetadata.SupportsPartialPayments`, `ICheckoutService.ProcessMultiPaymentCheckoutAsync` |
| Notifications & Jobs | None | 13 notifications in `src/Merchello.Core/Notifications/GiftCard/`, digital delivery handler, expiration `BackgroundService` |
| API & UI | None | `GiftCardsApiController`, `CheckoutGiftCardsApiController`, `src/Merchello/Client/src/gift-cards/`, storefront UI, tests |

---

## Domain Model & Database Schema

### `GiftCard` (`merchelloGiftCards`) — Exists

| Column / Property | Type / Constraints | Notes |
| --- | --- | --- |
| `Id` | `Guid` PK | Default `GuidExtensions.NewSequentialGuid` |
| `Code` | `string` (req, max 50, **unique index**) | Redemption code (`GC-XXXXXXXXXXXX`) |
| `Pin` | `string?` (max 10) | Optional PIN; widen via migration if storing salted hash |
| `CardType` | `GiftCardType` | Default `Digital` |
| `InitialBalance`, `CurrentBalance` | `decimal(18,4)` | Original and remaining balance |
| `CurrencyCode` | `string` (req, max 3) | ISO 4217, default `"USD"` |
| `Status` | `GiftCardStatus` (**indexed**) | Default `Inactive` |
| `IsReloadable` | `bool` | Allows `ReloadAsync` when `true` |
| `PurchasedByCustomerId` / `PurchasedByCustomer` | `Guid?` (**indexed**, FK → `merchelloCustomers`, `NoAction`) | `NoAction` required by SQL Server (dual FK paths to `Customer`) |
| `IssuedToCustomerId` / `IssuedToCustomer` | `Guid?` (**indexed**, FK → `merchelloCustomers`, `NoAction`) | Owner/recipient customer |
| `RecipientEmail`, `RecipientName`, `PersonalMessage` | `string?` (max 254 / 200 / 1000) | Digital delivery metadata |
| `SourceInvoiceId`, `SourceLineItemId` | `Guid?` | Purchase origin links |
| `ActivationDate`, `ExpirationDate` | `DateTime?` | Validity window (UTC) |
| `PhysicalCardNumber`, `BatchNumber` | `string?` (max 50 / 50) | Printed card & bulk batch tracking |
| `Transactions` | `ICollection<GiftCardTransaction>?` | Navigation collection |
| `DateCreated`, `DateUpdated` | `DateTime` | Default `DateTime.UtcNow` |
| `ExtendedData` | `Dictionary<string, object>` (JSON) | `ToJsonConversion(null)`; unwrap via `.UnwrapJsonElement()` |

### `GiftCardTransaction` (`merchelloGiftCardTransactions`) — Exists

| Column / Property | Type / Constraints | Notes |
| --- | --- | --- |
| `Id` | `Guid` PK | Default `GuidExtensions.NewSequentialGuid` |
| `GiftCardId` / `GiftCard` | `Guid` (**indexed**, FK → `merchelloGiftCards`, `Cascade`) | Parent card |
| `TransactionType` | `GiftCardTransactionType` | Ledger event type |
| `Amount` | `decimal(18,4)` | Positive for credits, negative for debits |
| `BalanceAfter` | `decimal(18,4)` | Running balance snapshot after mutation |
| `InvoiceId`, `PaymentId`, `ReturnId` | `Guid?` | Optional cross-entity audit references |
| `Description`, `TransactionReference`, `PerformedBy` | `string?` (max 500 / 200 / 255) | Audit metadata and idempotency reference |
| `DateCreated` | `DateTime` | Default `DateTime.UtcNow` |

### Enums & Required Enum Delta

- **`GiftCardType`** (exists): `Digital = 1`, `Physical = 2`, `StoreCredit = 3` (issued from returns).
- **`GiftCardStatus`** (exists): `Inactive = 0` (not yet activated), `Active = 10` (ready to use), `Depleted = 20` (zero balance), `Expired = 30` (past expiration), `Suspended = 40` (temporarily disabled), `Cancelled = 50` (permanently disabled).
- **`GiftCardTransactionType`** (exists): `Activation = 1`, `Redemption = 2`, `Reload = 3`, `Refund = 4`, `Adjustment = 5`, `Expiration = 6`, `Transfer = 7`, `Cancellation = 8`.
- **`LineItemType` delta** (`src/Merchello.Core/Accounting/Models/LineItemType.cs`): currently `Product = 0, Custom = 1, Shipping = 2, Discount = 3, Addon = 4`. Append `GiftCard = 5` (never renumber existing members; persisted as `int`).

---

## Factory, Service Contract & DTOs

### `GiftCardFactory` (`src/Merchello.Core/GiftCards/Factories/GiftCardFactory.cs`)

- Owns all `GiftCard` and `GiftCardTransaction` instantiation (never `new GiftCard {}` in services/controllers).
- `GenerateCode()` → `GC-` + 12 uppercase alphanumeric characters; `GeneratePin()` → 4-digit PIN (`1000`–`9999`). Use `RandomNumberGenerator` (CSPRNG), not `Guid.NewGuid()` / `System.Random`, and retry on unique-code collisions.

### `IGiftCardService` (`src/Merchello.Core/GiftCards/Services/Interfaces/IGiftCardService.cs`)

All async methods accept `CancellationToken cancellationToken = default` and use RORO parameter records:

| Category | Signatures |
| --- | --- |
| Lifecycle | `CreateGiftCardAsync(CreateGiftCardParameters)` → `CrudResult<GiftCard>`; `ActivateGiftCardAsync(Guid giftCardId)` → `CrudResult<GiftCard>`; `SuspendGiftCardAsync(Guid giftCardId, string reason)` → `CrudResult<GiftCard>`; `CancelGiftCardAsync(Guid giftCardId, string reason)` → `CrudResult<GiftCard>` |
| Balance | `RedeemAsync(RedeemGiftCardParameters)` → `RedemptionResult`; `ReloadAsync(ReloadGiftCardParameters)` → `CrudResult<GiftCard>`; `RefundToGiftCardAsync(RefundToGiftCardParameters)` → `CrudResult<GiftCard>`; `AdjustBalanceAsync(AdjustGiftCardBalanceParameters)` → `CrudResult<GiftCard>` |
| Queries | `CheckBalanceAsync(string code, string? pin = null)` → `CheckBalanceResult`; `GetGiftCardAsync(Guid id)` → `GiftCard?`; `GetGiftCardByCodeAsync(string code)` → `GiftCard?`; `GetGiftCardsForCustomerAsync(Guid customerId)` → `IEnumerable<GiftCard>`; `QueryGiftCardsAsync(GiftCardQueryParameters)` → `PaginatedList<GiftCard>`; `GetTransactionsAsync(Guid giftCardId)` → `IEnumerable<GiftCardTransaction>` |
| Utility | `GenerateCode()` → `string`; `GeneratePin()` → `string`; `ValidateCodeAsync(string code, string? pin = null)` → `bool` |

### DTOs (`src/Merchello.Core/GiftCards/Dtos/`)

| DTO | Purpose & Key Fields |
| --- | --- |
| `GiftCardDto` | Standard API read model (include backend-computed `statusLabel` / `statusCssClass`) |
| `GiftCardDetailDto` | Full card view including ordered `Transactions` |
| `GiftCardListItemDto` | Paginated backoffice table row |
| `CreateGiftCardDto` | Admin creation: `InitialBalance`, `CurrencyCode = "USD"`, `CardType = Digital`, `IsReloadable`, `ExpirationDate?`, `RecipientEmail?`, `RecipientName?`, `PersonalMessage?`, `ActivateImmediately = true` |
| `PurchaseGiftCardDto` | Storefront gift card purchase payload (recipient info, message, denomination) |
| `RedeemGiftCardDto` | Checkout application: `Code`, `Pin?`, `Amount?` (`null` = apply up to full available balance) |
| `CheckBalanceDto` | Storefront balance lookup request (`Code`, `Pin?`) |
| `CheckBalanceResultDto` | `IsValid`, `CurrentBalance?`, `CurrencyCode?`, `ExpirationDate?`, `ErrorMessage?` |

---

## Checkout, Payments & Cross-Subsystem Integration

### `GiftCardPaymentProvider` (`src/Merchello.Core/GiftCards/Providers/GiftCardPaymentProvider.cs`)

Inherits `PaymentProviderBase` (auto-discovered via `ExtensionManager`):

- **Metadata:** `Alias = "gift-card"`, `DisplayName = "Gift Card"`, `SupportsRefunds = true`, `SupportsPartialRefunds = true`, `SupportsPartialPayments = true` *(requires adding `SupportsPartialPayments` to `PaymentProviderMetadata`)*.
- **Payment Method (`GetAvailablePaymentMethods()`):** register inline/form method using `PaymentIntegrationType.DirectForm` *(original spec wrote `Inline` on metadata; current codebase places `IntegrationType` on `PaymentMethodDefinition` with values `Redirect | HostedFields | Widget | DirectForm`)*. Implement `CreatePaymentSessionAsync()` alongside payment/refund methods.
- **`ProcessPaymentAsync`:** extract code (+ optional PIN and amount), validate and debit via `IGiftCardService.RedeemAsync`, return `PaymentResult` with transaction reference.
- **`RefundPaymentAsync`:** credit amount back via `IGiftCardService.RefundToGiftCardAsync` (`GiftCardTransactionType.Refund`).

### Split / Multi-Payment Checkout (`ICheckoutService`)

Add `ProcessMultiPaymentCheckoutAsync(MultiPaymentCheckoutParameters, CancellationToken)` → `Task<CrudResult<Invoice>>`:

1. Apply gift card payment(s) first against the payable invoice total.
2. Calculate remaining balance; if `> 0`, charge the primary payment provider for the remainder.
3. Persist invoice with multiple `Payment` records; recalculate status via `IPaymentService.CalculatePaymentStatus()`.
4. **Failure compensation:** if the primary payment fails after a gift card debit, immediately reverse/refund the gift card transaction so balances are never lost.

### Core Integration Points

1. **`ICheckoutService`:** purchase `LineItemType.GiftCard` items (non-taxable at purchase; tax applies when redeemed), apply/remove gift cards on checkout, and run multi-payment checkout. Issue & activate purchased cards on invoice payment completion (email digital cards via existing outbound email pipeline).
2. **`IPaymentService`:** process gift card payments/refunds and aggregate split payments on one invoice.
3. **`IReturnService` (planned):** when `Return.ReturnType == ReturnType.StoreCredit`, create an active `GiftCardType.StoreCredit` card for `Return.RefundAmount` and persist `Return.GiftCardId` + `GiftCardTransaction.ReturnId`.

---

## Notifications (`src/Merchello.Core/Notifications/GiftCard/`)

Use `MerchelloCancelableNotification` for cancelable pre-events and `MerchelloNotification` for post-events; follow `[NotificationHandlerPriority(N)]` (side-effect handlers like email at `2100` must catch/log and never rethrow).

| Cancelable (Before) | Post-Event (After) |
| --- | --- |
| `GiftCardCreatingNotification` | `GiftCardCreatedNotification`, `GiftCardBalanceAdjustedNotification` |
| `GiftCardActivatingNotification` | `GiftCardActivatedNotification`, `GiftCardExpiringNotification` |
| `GiftCardRedeemingNotification` | `GiftCardRedeemedNotification`, `GiftCardExpiredNotification` |
| `GiftCardReloadingNotification` | `GiftCardReloadedNotification`, `GiftCardSuspendedNotification`, `GiftCardCancelledNotification` |

- `GiftCardExpiringNotification` (pre-expiration warning) and `GiftCardExpiredNotification` require a `BackgroundService` gated by `HostedServiceRuntimeGate` (`RunIsolatedAsync`, `WaitForRunLevelAsync`, `ExecuteWithSqliteLockRetryAsync`) using `IServiceScopeFactory`.

---

## API Endpoints

### Backoffice: `src/Merchello/Controllers/GiftCardsApiController.cs`

Inherits `MerchelloApiControllerBase` (`[ApiVersion("1.0")]`, base `/umbraco/api/v1`):

| Method | Route | Action |
| --- | --- | --- |
| `GET` | `/gift-cards` | Paginated query (`QueryGiftCardsAsync`) |
| `GET` | `/gift-cards/{id}` | Get full details (`GiftCardDetailDto`) |
| `GET` | `/gift-cards/by-code/{code}` | Lookup by redemption code |
| `POST` | `/gift-cards` | Create card (`CreateGiftCardDto`) |
| `POST` | `/gift-cards/{id}/activate` | Activate inactive card |
| `POST` | `/gift-cards/{id}/suspend` | Temporarily suspend with reason |
| `POST` | `/gift-cards/{id}/cancel` | Permanently cancel with reason |
| `POST` | `/gift-cards/{id}/reload` | Add funds (`IsReloadable` required) |
| `POST` | `/gift-cards/{id}/adjust` | Manual positive/negative balance adjustment |
| `GET` | `/gift-cards/{id}/transactions` | Transaction ledger for card |

### Storefront: `src/Merchello/Controllers/CheckoutGiftCardsApiController.cs`

Storefront checkout API (`[Route("api/merchello")]`, matching `CheckoutApiController`'s `/api/merchello/checkout/*` prefix):

| Method | Route | Action |
| --- | --- | --- |
| `POST` | `/checkout/gift-cards/check-balance` | Validate code/PIN & return `CheckBalanceResultDto` |
| `POST` | `/checkout/gift-cards/apply` | Apply card (`RedeemGiftCardDto`) to active basket/session |
| `DELETE` | `/checkout/gift-cards/{id}` | Remove applied card from active basket/session |

---

## Backoffice UI (`src/Merchello/Client/src/gift-cards/`)

Follow Umbraco v17 Lit/UUI rules (strict TS, `formatCurrency`, DTO-driven status badges, no `innerHTML`):

- `components/`: `gift-cards-list.element.ts`, `gift-card-detail.element.ts`, `gift-card-transactions.element.ts`, `gift-card-balance-display.element.ts`
- `modals/`: `create-gift-card-modal.element.ts`, `reload-gift-card-modal.element.ts`, `adjust-balance-modal.element.ts`, `suspend-gift-card-modal.element.ts`
- `contexts/`: `gift-cards-workspace.context.ts` · `types/`: `gift-cards.types.ts` · `manifest.ts`

---

## Security, Concurrency & Edge Cases

- **Code/PIN Security:** generate codes/PINs with CSPRNG; validate PINs with constant-time comparison; apply ASP.NET Core rate limiting to `check-balance` and `apply` endpoints; return generic errors on invalid code/PIN to avoid card-enumeration oracle leaks.
- **Atomic Balance & Concurrency:** execute all balance mutations inside `IEFCoreScopeProvider<MerchelloDbContext>` without nested `BeginTransactionAsync()`. Guard `RedeemAsync` against concurrent double-spend (optimistic concurrency token or atomic conditional balance check `CurrentBalance >= amount`) and deduplicate retries via `Payment.IdempotencyKey` / `GiftCardTransaction.TransactionReference`.
- **State Machine Invariants:** redemption requires `Status == Active`, `CurrentBalance > 0`, `ActivationDate <= utcNow`, and `ExpirationDate is null or > utcNow`. Transition `Active → Depleted` when `CurrentBalance == 0`; reactivate `Depleted → Active` on refund/reload if unexpired and not `Suspended`/`Cancelled`. Reject `ReloadAsync` when `IsReloadable == false`. Disallow purchasing gift cards with a gift card unless explicitly enabled.
- **Multi-Currency:** validate `GiftCard.CurrencyCode` matches invoice currency (or convert via locked invoice `PricingExchangeRate`) and populate `Payment.AmountInStoreCurrency` for reporting.

---

## Implementation Sequence

1. ~~Entity models, enums, EF mappings, `MerchelloDbContext` sets, and initial migrations~~ *(already done)*.
2. Append `LineItemType.GiftCard = 5` and add `PaymentProviderMetadata.SupportsPartialPayments` (+ optional schema migration via `.\scripts\add-migration.ps1` if adding concurrency token or hashed PIN column).
3. Implement `GiftCardFactory`, DTOs, RORO parameter/result models, and `IGiftCardService` + implementation; register in DI.
4. Implement the 13 `Notifications/GiftCard/*` types, digital delivery email handler, and `HostedServiceRuntimeGate`-backed expiration job.
5. Implement `GiftCardPaymentProvider` and `ICheckoutService.ProcessMultiPaymentCheckoutAsync` (with split-payment compensation).
6. Implement `GiftCardsApiController` (backoffice) and `CheckoutGiftCardsApiController` (storefront, rate-limited).
7. Build backoffice Lit components under `src/Merchello/Client/src/gift-cards/`, storefront checkout/balance UI, and xUnit/integration tests.
