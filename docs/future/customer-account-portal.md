# Customer Account Portal API

Public self-service API enabling authenticated Umbraco Members to view and update their profile, browse paginated order history with order/shipment details, and manage saved billing/shipping addresses (with checkout reuse).

## Status & Existing Scaffolding

**Status:** Database schema and `CustomerAddress` entity are already scaffolded and migrated; portal DTOs, factory, service methods, and API endpoints remain unbuilt.

| Component | State | Codebase Location / Notes |
| --- | --- | --- |
| `CustomerAddress` & `AddressType` | **Exists** | `src/Merchello.Core/Customers/Models/CustomerAddress.cs`, `AddressType.cs` |
| EF Mapping & `DbSet` | **Exists** | `src/Merchello.Core/Customers/Mapping/CustomerAddressDbMapping.cs`, `MerchelloDbContext.CustomerAddresses` |
| DB Table (`merchelloCustomerAddresses`) | **Exists** | Created in both SQLite (`20260220140323_Initial`) and SQL Server (`20260220140327_Initial`) migrations — **no migration needed** unless schema changes |
| `Customer` & Member Linking | **Exists** | `Customer.MemberKey` (filtered index), `ICustomerService.GetByMemberKeyAsync()`, `CheckoutMemberService` (`sign-in`, `sign-out`, `forgot-password`, `reset-password`), `CheckoutPasswordResetController` |
| Adjacent Member-Auth Storefront APIs | **Exists** | `StorefrontSavedPaymentMethodsController` (`api/merchello/storefront/payment-methods`), `DownloadsController` (`api/merchello/downloads`), `StorefrontApiController` (`api/merchello/storefront`), `CheckoutApiController` (`api/merchello/checkout`) |
| Backoffice Customer API | **Exists** | `CustomersApiController` (`umbraco/api/v1/customers`) — admin CRUD, segments, outstanding balances, and PDF statements only |
| `CustomerAddressFactory` | **Unbuilt** | Planned in `src/Merchello.Core/Customers/Factories/` |
| Portal DTOs (10 types) | **Unbuilt** | Planned in `src/Merchello.Core/Customers/Dtos/` |
| `ICustomerService` Portal Methods (9) | **Unbuilt** | Planned extensions on `ICustomerService` / `CustomerService` |
| `CustomerAccountApiController` (9 routes) | **Unbuilt** | Planned at `src/Merchello/Controllers/CustomerAccountApiController.cs` (`api/merchello/account`) |
| Checkout Saved Addresses Endpoint | **Unbuilt** | Planned `GET /api/merchello/checkout/saved-addresses` on `CheckoutApiController` |
| Reorder Endpoint | **Unbuilt (TBD)** | Identified in gap analysis; API/service contract not yet designed |

## Feature Scope & Gap Matrix

| Feature | Current Merchello State | Planned Action |
| --- | --- | --- |
| Customer login / password reset | Exists via Umbraco Members + `CheckoutApiController` / `CheckoutPasswordResetController` | Reuse `IMemberManager` |
| Profile viewing & editing | Backend/backoffice only (`CustomersApiController`) | Extend with self-service `GET`/`PUT /profile` |
| Order history & detail view | Backend/backoffice only (`IInvoiceService`) | Extend with customer-scoped `GET /orders` & `/orders/{id}` |
| Saved addresses | Entity, EF mapping & DB table exist; no service/API | Add factory, service CRUD, `/addresses` API & checkout reuse |
| Reorder | Missing | Deferred — design basket re-population from prior invoice |

## Data Model & Schema (Already Migrated)

**Table:** `merchelloCustomerAddresses` (`MerchelloDbContext.CustomerAddresses`)
**Enum:** `AddressType` — `Billing = 1`, `Shipping = 2`, `Both = 3`
**Index & FK:** `IX_merchelloCustomerAddresses_CustomerId`; FK `CustomerId` → `merchelloCustomers.Id` with `OnDelete(DeleteBehavior.Cascade)` (`HasOne(x => x.Customer).WithMany()`).

| Column / Property | Type | Max Length / Default | Constraints & Notes |
| --- | --- | --- | --- |
| `Id` | `Guid` | `GuidExtensions.NewSequentialGuid` | PK, required |
| `CustomerId` | `Guid` | — | Required, indexed FK → `Customer.Id` (cascade delete) |
| `Label` | `string?` | 100 | Friendly label (e.g. `"Home"`, `"Work"`) |
| `AddressType` | `AddressType` (`int`) | `AddressType.Both` (3) | `Billing` (1), `Shipping` (2), `Both` (3) |
| `IsDefault` | `bool` | `false` | Default address flag |
| `Name` | `string?` | 200 | Recipient full name |
| `Company` | `string?` | 200 | Optional company name |
| `AddressOne` | `string?` | 500 | Street address line 1 |
| `AddressTwo` | `string?` | 500 | Street address line 2 |
| `TownCity` | `string?` | 200 | City / town |
| `CountyState` | `string?` | 200 | County / state / province name |
| `CountyStateCode` | `string?` | 20 | Region/state code (maps to/from `AddressDto.RegionCode`) |
| `PostalCode` | `string?` | 20 | Postal / ZIP code |
| `Country` | `string?` | 100 | Country display name |
| `CountryCode` | `string?` | 10 | ISO country code |
| `Phone` | `string?` | 50 | Optional phone number |
| `DateCreated` | `DateTime` | `DateTime.UtcNow` | UTC creation timestamp |
| `DateUpdated` | `DateTime` | `DateTime.UtcNow` | UTC last-modified timestamp |
| `Customer` | `virtual Customer?` | — | Navigation property |

## Planned DTO Contracts

Location: `src/Merchello.Core/Customers/Dtos/` (one public type per file).

| DTO | Fields & Validation |
| --- | --- |
| `CustomerProfileDto` | `Id` (`Guid`), `Email` (`string`), `FirstName?`, `LastName?`, `AcceptsMarketing` (`bool`), `DateCreated` (`DateTime`), `OrderCount` (`int`), `TotalSpent` (`decimal`), `FormattedTotalSpent` (`string`) |
| `UpdateCustomerProfileDto` | `FirstName?`, `LastName?`, `AcceptsMarketing?` (all optional; email is not updated through this endpoint) |
| `CustomerAddressDto` | `Id` (`Guid`), `Label?`, `AddressType`, `IsDefault` (`bool`), `Name?`, `Company?`, `AddressOne?`, `AddressTwo?`, `TownCity?`, `CountyState?`, `CountyStateCode?`, `PostalCode?`, `Country?`, `CountryCode?`, `Phone?` |
| `CreateCustomerAddressDto` | `Label?`, `AddressType` (default `Both`), `IsDefault`, `[Required] Name`, `Company?`, `[Required] AddressOne`, `AddressTwo?`, `[Required] TownCity`, `CountyState?`, `CountyStateCode?`, `[Required] PostalCode`, `[Required] Country`, `[Required] CountryCode`, `Phone?` |
| `UpdateCustomerAddressDto` | Same fields as `CreateCustomerAddressDto`, all nullable (`AddressType?`, `IsDefault?`, all strings nullable) for partial updates |
| `CustomerOrderHistoryDto` | `Orders` (`List<CustomerOrderListItemDto>`), `TotalOrders` (`int`), `Page` (`int`), `PageSize` (`int`) |
| `CustomerOrderListItemDto` | `Id` (`Guid`), `InvoiceNumber`, `DateCreated`, `Total`, `FormattedTotal`, `CurrencySymbol`, `PaymentStatus`, `FulfillmentStatus`, `ItemCount` (`int`) |
| `CustomerOrderDetailDto` | `Id` (`Guid`), `InvoiceNumber`, `DateCreated`, `BillingAddress` (`AddressDto?`), `ShippingAddress` (`AddressDto?`), `LineItems` (`List<CustomerOrderLineItemDto>`), `SubTotal`, `Discount`, `Shipping`, `Tax`, `Total`, `CurrencySymbol`, `PaymentStatus`, `FulfillmentStatus`, `Shipments` (`List<CustomerShipmentDto>`) |
| `CustomerOrderLineItemDto` | `Id` (`Guid`), `Name`, `Sku?`, `Quantity` (`int`), `UnitPrice`, `Total`, `ImageUrl?`, `ProductUrl?` |
| `CustomerShipmentDto` | `Id` (`Guid`), `TrackingNumber?`, `Carrier?`, `TrackingUrl?`, `DateShipped` (`DateTime?`), `Items` (`List<string>`) |

## Service Contract Extensions

Add to `ICustomerService` (`src/Merchello.Core/Customers/Services/Interfaces/ICustomerService.cs`) and implement in `CustomerService`:

```csharp
// Profile
Task<CustomerProfileDto?> GetProfileAsync(Guid customerId, CancellationToken ct = default);
Task<CrudResult<Customer>> UpdateProfileAsync(Guid customerId, UpdateCustomerProfileDto dto, CancellationToken ct = default);

// Saved Addresses (all queries/mutations scoped to customerId)
Task<List<CustomerAddressDto>> GetAddressesAsync(Guid customerId, CancellationToken ct = default);
Task<CustomerAddressDto?> GetAddressAsync(Guid customerId, Guid addressId, CancellationToken ct = default);
Task<CrudResult<CustomerAddress>> CreateAddressAsync(Guid customerId, CreateCustomerAddressDto dto, CancellationToken ct = default);
Task<CrudResult<CustomerAddress>> UpdateAddressAsync(Guid customerId, Guid addressId, UpdateCustomerAddressDto dto, CancellationToken ct = default);
Task<bool> DeleteAddressAsync(Guid customerId, Guid addressId, CancellationToken ct = default);

// Order History (validates invoice ownership by customerId)
Task<CustomerOrderHistoryDto> GetOrderHistoryAsync(Guid customerId, int page = 1, int pageSize = 20, CancellationToken ct = default);
Task<CustomerOrderDetailDto?> GetOrderDetailAsync(Guid customerId, Guid invoiceId, CancellationToken ct = default);
```

## Public API Endpoints

### `CustomerAccountApiController`

Location: `src/Merchello/Controllers/CustomerAccountApiController.cs`
Attributes: `[ApiController]`, `[Route("api/merchello/account")]`, `[Authorize]`, `[ApiExplorerSettings(GroupName = Constants.StorefrontApiName)]`, `[MapToApi(Constants.StorefrontApiName)]`.
Dependencies: `ICustomerService`, `IMemberManager`, `ILogger<CustomerAccountApiController>`.
Customer resolution: `IMemberManager.GetCurrentMemberAsync()` → `ICustomerService.GetByMemberKeyAsync(member.Key, ct)`; return `401 Unauthorized` when either is null.

| Method | Route | Input | Responses |
| --- | --- | --- | --- |
| `GET` | `/api/merchello/account/profile` | — | `200 CustomerProfileDto`, `401` |
| `PUT` | `/api/merchello/account/profile` | `UpdateCustomerProfileDto` | `200 CustomerProfileDto` (re-fetched), `400`, `401` |
| `GET` | `/api/merchello/account/orders` | `?page=1&pageSize=20` | `200 CustomerOrderHistoryDto`, `401` |
| `GET` | `/api/merchello/account/orders/{id:guid}` | `id` (Invoice ID) | `200 CustomerOrderDetailDto`, `404`, `401` |
| `GET` | `/api/merchello/account/addresses` | — | `200 List<CustomerAddressDto>`, `401` |
| `POST` | `/api/merchello/account/addresses` | `CreateCustomerAddressDto` | `201 CustomerAddressDto` (`CreatedAtAction` → `GetAddress`), `400`, `401` |
| `GET` | `/api/merchello/account/addresses/{id:guid}` | `id` (Address ID) | `200 CustomerAddressDto`, `404`, `401` |
| `PUT` | `/api/merchello/account/addresses/{id:guid}` | `id`, `UpdateCustomerAddressDto` | `200 CustomerAddressDto` (re-fetched), `400`, `404` (not found), `401` |
| `DELETE` | `/api/merchello/account/addresses/{id:guid}` | `id` | `204 NoContent`, `404`, `401` |

### Checkout Integration (`CheckoutApiController`)

| Method | Route | Auth & Behavior |
| --- | --- | --- |
| `GET` | `/api/merchello/checkout/saved-addresses` | `[Authorize]`. Resolves customer via `IMemberManager` + `ICustomerService.GetByMemberKeyAsync()` (both are already optional constructor dependencies on `CheckoutApiController`). Returns `200 []` when no linked `Customer` exists yet; otherwise returns `List<CustomerAddressDto>`. |

## Security, Invariants & Codebase Alignment

- **Authentication & IDOR Isolation:** Require Umbraco Member auth (`[Authorize]` + `IMemberManager`). Every service query and mutation must filter by `CustomerId`; return `404` if an order or address does not exist or belongs to another customer.
- **Validation & `CrudResult<T>`:** Enforce Data Annotations (`[Required]`) on `CreateCustomerAddressDto`. Check `result.Success` (actual property on `CrudResult<T>`, not `Successful`) and map not-found failures to `404` vs validation failures to `400`.
- **Single Source of Truth & Multi-Currency Math:**
  - Calculate `PaymentStatus` via synchronous `IPaymentService.CalculatePaymentStatus()` — never duplicate status derivation.
  - Exclude soft-deleted invoices (`!i.IsDeleted`) from `OrderCount`, `TotalSpent`, `GetOrderHistoryAsync`, and `GetOrderDetailAsync`.
  - Sum `TotalSpent` in store currency (`TotalInStoreCurrency ?? Total`) so multi-currency orders aggregate consistently; avoid SQLite-unsupported EF projection aggregates (`Min`/`Max`).
  - Derive `CustomerOrderDetailDto.Shipping` from `invoice.Orders.Sum(o => o.ShippingCost)` and map `CustomerShipmentDto.DateShipped` from `Shipment.ShippedDate`.
- **Factories, Transactions & Notifications:**
  - Create `CustomerAddressFactory` instead of calling `new CustomerAddress` directly in `CustomerService`.
  - When `IsDefault = true` on create/update, clear `IsDefault` on sibling customer addresses (respecting `AddressType`/`Both` overlap) inside the single `EFCoreScope` transaction without calling `BeginTransactionAsync()`.
  - Publish existing `CustomerSavingNotification` / `CustomerSavedNotification` in `UpdateProfileAsync` (consistent with `CustomerService.UpdateAsync`).
- **Region Code Alignment:** Existing `CustomerAddress` entity/table uses `CountyStateCode`, while canonical `Locality.Dtos.AddressDto` uses `RegionCode` (used on `CustomerOrderDetailDto` and checkout APIs). Map `CountyStateCode` ↔ `RegionCode` explicitly at checkout pre-fill boundaries, and confirm before shipping whether `CustomerAddressDto` keeps `CountyStateCode` or aligns to `RegionCode`.
- **Storefront Portal Ecosystem:** Existing member-authenticated controllers (`StorefrontSavedPaymentMethodsController` at `/api/merchello/storefront/payment-methods` and `DownloadsController` at `/api/merchello/downloads/customer`) already follow the `IMemberManager` → `GetByMemberKeyAsync` pattern and pair directly with `/api/merchello/account/*`.

## Implementation Sequence

1. ~~Create `CustomerAddress` entity, `AddressType`, EF mapping, `DbSet`, and migrations~~ *(already complete)*.
2. Add `CustomerAddressFactory` and the 10 DTO files under `src/Merchello.Core/Customers/Dtos/` (optionally wrapping service inputs in RORO `*Parameters` models to match existing `ICustomerService` methods).
3. Extend `ICustomerService` and implement profile, saved-address CRUD, and order history/detail methods in `CustomerService`.
4. Add `CustomerAccountApiController` (`api/merchello/account`) and `GET /api/merchello/checkout/saved-addresses` on `CheckoutApiController`; register `CustomerAddressFactory` in DI.
5. Add unit and integration tests covering Umbraco Member auth, cross-customer IDOR isolation, default-address toggling, pagination, and multi-currency order stats.
6. Document the endpoints under `docs/documentation/api/` and design the deferred reorder endpoint when prioritized.

## Related Documentation

- [Customer Management](../documentation/customers/customer-management.md)
- [Storefront API](../documentation/api/storefront-api.md)
- [Checkout Authentication](../documentation/checkout/checkout-authentication.md)
- [Saved Payment Methods](../documentation/payments/saved-payment-methods.md)
- [Downloads API](../documentation/api/downloads-api.md)
- [Planned Features](../documentation/planned/planned-features.md)
