---
description: Roadmap of Merchello's scaffolded EF Core entities for Gift Cards, Subscriptions, Returns/RMA, Product Search, Audit Trail, and Customer Portal saved addresses.
---

# Planned Features

Merchello scaffolds **10 EF Core tables and domain models** in [`MerchelloDbContext`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Data/Context/MerchelloDbContext.cs) for roadmap features that do not yet have service layers, API controllers, or backoffice UI. Design specs live in [`docs/future/`](https://github.com/YodasMyDad/Merchello/tree/main/docs/future).

!!! note "Current status"
    All entities below have EF Core mappings and migrations (SQLite + SQL Server), but no runtime services, API endpoints, or UI yet.

## Gift Cards

Digital, physical, and store-credit gift cards with balance tracking and transaction history.

- **`GiftCard`** (`DbSet<GiftCard>`): `Code`, `Pin?`, `CardType`, `InitialBalance`, `CurrentBalance`, `CurrencyCode`, `Status`, `IsReloadable`, `PurchasedByCustomerId?`, `IssuedToCustomerId?`, `RecipientEmail?`, `RecipientName?`, `PersonalMessage?`, `SourceInvoiceId?`, `SourceLineItemId?`, `ActivationDate?`, `ExpirationDate?`, `PhysicalCardNumber?`, `BatchNumber?`, `ExtendedData`.
- **`GiftCardTransaction`** (`DbSet<GiftCardTransaction>`): `GiftCardId`, `TransactionType`, `Amount`, `BalanceAfter`, `InvoiceId?`, `PaymentId?`, `ReturnId?`, `Description?`, `TransactionReference?`, `PerformedBy?`, `DateCreated`.
- **Enums:**
  - `GiftCardStatus`: `Inactive (0)`, `Active (10)`, `Depleted (20)`, `Expired (30)`, `Suspended (40)`, `Cancelled (50)`
  - `GiftCardType`: `Digital (1)`, `Physical (2)`, `StoreCredit (3)`
  - `GiftCardTransactionType`: `Activation (1)`, `Redemption (2)`, `Reload (3)`, `Refund (4)`, `Adjustment (5)`, `Expiration (6)`, `Transfer (7)`, `Cancellation (8)`
- **Planned capabilities:** Purchase as products, email delivery, checkout redemption, reloads, return-to-store-credit issuance, and backoffice balance/suspension management.

## Subscriptions

Recurring billing linked to payment providers and Merchello invoices.

- **`Subscription`** (`DbSet<Subscription>`): `CustomerId`, `ProductId`, `PlanName`, `PaymentProviderAlias`, `ProviderSubscriptionId`, `ProviderCustomerId?`, `ProviderPlanId?`, `Status`, `BillingInterval`, `BillingIntervalCount`, `Amount`, `CurrencyCode`, `AmountInStoreCurrency?`, `Quantity`, `HasTrial`, `TrialEndsAt?`, `CurrentPeriodStart?`, `CurrentPeriodEnd?`, `NextBillingDate?`, `CancelledAt?`, `EndedAt?`, `CancellationReason?`, `IsPaused`, `PausedAt?`, `ResumeAt?`, `ExtendedData`.
- **`SubscriptionInvoice`** (`DbSet<SubscriptionInvoice>`): `SubscriptionId`, `InvoiceId`, `PeriodStart`, `PeriodEnd`, `ProviderInvoiceId?`, `DateCreated`.
- **Enums:**
  - `SubscriptionStatus`: `Trialing (10)`, `Active (20)`, `PastDue (30)`, `Paused (40)`, `Cancelled (50)`, `Ended (60)`, `Unpaid (70)`
  - `BillingInterval`: `Daily (1)`, `Weekly (7)`, `Monthly (30)`, `Yearly (365)`
- **Planned capabilities:** Subscription catalog products, provider lifecycle sync, trial/pause/cancel handling, webhook-driven renewal invoices.

## Returns / RMA

Line-item returns workflow with condition grading, restocking, and refund/exchange/store-credit resolution.

- **`Return`** (`DbSet<Return>`): `InvoiceId`, `OrderId?`, `CustomerId`, `RmaNumber`, `Status`, `ReturnType`, `CustomerNotes`, `StaffNotes?`, `ApprovedBy?`, `RejectionReason?`, `TrackingNumber?`, `Carrier?`, `RefundAmount`, `RestockingFee`, `CurrencyCode`, `RefundAmountInStoreCurrency?`, `RefundPaymentId?`, `GiftCardId?`, `DateRequested`, `DateApproved?`, `DateRejected?`, `DateReceived?`, `DateCompleted?`, `ExtendedData`.
- **`ReturnLineItem`** (`DbSet<ReturnLineItem>`): `ReturnId`, `OriginalLineItemId`, `ProductId?`, `WarehouseId?`, `Sku?`, `Name?`, `QuantityRequested`, `QuantityReceived`, `QuantityRestocked`, `UnitPrice`, `RefundAmount`, `ReturnReasonId`, `CustomerComments?`, `Condition`, `ShouldRestock`.
- **`ReturnReason`** (`DbSet<ReturnReason>`): `Name`, `Description?`, `RequiresCustomerComment`, `IsActive`, `SortOrder`.
- **Enums:**
  - `ReturnStatus`: `Requested (10)` -> `Pending (20)` -> `Approved (30)` / `Rejected (40)` -> `InTransit (50)` -> `Received (60)` -> `Processing (70)` -> `Completed (80)` / `Cancelled (90)`
  - `ReturnType`: `Refund (1)`, `Exchange (2)`, `StoreCredit (3)`
  - `ReturnLineItemCondition`: `Unknown (0)`, `New (1)`, `LikeNew (2)`, `Used (3)`, `Damaged (4)`, `Defective (5)`
- **Planned capabilities:** Storefront RMA requests, staff approval/rejection, return tracking, receipt condition inspection, inventory restocking, and restocking fees.

## Product Search

Pluggable external search provider settings (e.g., Algolia, Elasticsearch, Meilisearch).

- **`SearchProviderSetting`** (`DbSet<SearchProviderSetting>`): `ProviderKey`, `IsActive`, `SettingsJson?`, `DateCreated`, `DateUpdated`.
- **Planned capabilities:** Single active external search provider, product indexing pipeline, and storefront search/facet delegation. *(Note: `ExtensionManager` does not yet include a search provider interface among its 12 currently discovered plugin types.)*

## Audit Trail

Entity-level compliance and change history log.

- **`AuditTrailEntry`** (`DbSet<AuditTrailEntry>`): `EntityType`, `EntityId`, `EntityReference?`, `Action`, `ActionDescription?`, `FieldName?`, `OldValue?`, `NewValue?`, `ChangesJson?`, `UserId?`, `UserName?`, `UserEmail?`, `IpAddress?`, `UserAgent?`, `DateCreated`, `CorrelationId?`, `Source?`, `ParentEntityId?`, `ParentEntityType?`, `ExtendedData`.
- **`AuditAction` enum:** Lifecycle (`Created`, `Updated`, `Deleted`), Status (`StatusChanged`, `Activated`, `Deactivated`, `Cancelled`, `Completed`), Financial (`PaymentReceived`, `PaymentRefunded`, `PriceChanged`, `DiscountApplied`, `DiscountRemoved`), Inventory (`StockReserved`, `StockAllocated`, `StockReleased`, `StockAdjusted`), Fulfillment (`ShipmentCreated`, `ShipmentUpdated`, `Shipped`, `Delivered`), Access (`Viewed`, `Exported`, `AccessGranted`, `AccessRevoked`), `Custom`.
- **Planned capabilities:** Notification-driven audit recording and searchable backoffice audit log filtered by entity, user, and date range.

## Customer Portal & Saved Addresses

Storefront self-service portal for signed-in customers covering order history, RMA requests, saved addresses, subscriptions, gift card balances, and digital downloads.

- **`CustomerAddress`** (`DbSet<CustomerAddress>` — scaffolded, no service/API yet): `CustomerId`, `Label?`, `AddressType` (`Billing = 1`, `Shipping = 2`, `Both = 3`), `IsDefault`, `Name?`, `Company?`, `AddressOne?`, `AddressTwo?`, `TownCity?`, `CountyState?`, `CountyStateCode?`, `PostalCode?`, `Country?`, `CountryCode?`, `Phone?`.
- **Already implemented building blocks:** Digital downloads (`IDigitalProductService`, `/api/merchello/downloads/*`) and vaulted saved payment methods (`/api/merchello/storefront/payment-methods`).

## Contributing

To implement a planned feature, review its spec in [`docs/future/`](https://github.com/YodasMyDad/Merchello/tree/main/docs/future) and follow [`AGENTS.md`](https://github.com/YodasMyDad/Merchello/blob/main/AGENTS.md):

1. Add a singleton [factory](../advanced/factories.md) and scoped service using `IEFCoreScopeProvider<MerchelloDbContext>`, RORO parameter models, and [`CrudResult<T>`](../advanced/crud-result-pattern.md).
2. Register the factory, service, and any notifications/jobs in the modular DI files under `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs` (`Services`, `Notifications`, `BackgroundJobs`, `Configuration`, `Host`) — and add a plugin interface to [`ExtensionManager`](../extending/extension-manager.md) if pluggable.
3. Add DTOs and a thin controller inheriting `MerchelloApiControllerBase` (`/umbraco/api/v1/...`).
4. Add backoffice UI components (TypeScript/Lit) and storefront views/controllers where applicable, backed by xUnit/Shouldly integration tests.

## Related Guides

- [Entity Relationships](../advanced/entity-relationships.md)
- [Factories Reference](../advanced/factories.md)
- [Extension Manager](../extending/extension-manager.md)
