---
description: Capture and validate checkout addresses with address lookup, quote and save flat-rate or live carrier shipping selections, and apply promo codes, automatic discounts, and gift cards.
---

# Checkout Addresses, Shipping & Discounts

This guide covers the core checkout steps between basket initialization and payment: capturing addresses, grouping items and selecting shipping, and applying discounts (all recalculated exclusively via `ICheckoutService.CalculateBasketAsync()`).

Sources: [CheckoutApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) · [ICheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) · [ICheckoutValidator.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutValidator.cs) · [ICheckoutDiscountService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutDiscountService.cs)

## Addresses

Saving addresses triggers full basket recalculation because tax rates, shipping options, currency mapping, and automatic discounts depend on destination.

### Saving Addresses (`POST /api/merchello/checkout/addresses`)

```json
{
  "email": "customer@example.com",
  "billingAddress": {
    "name": "Jane Smith", "company": "", "addressOne": "123 High Street", "addressTwo": "Flat 4",
    "townCity": "London", "countyState": "", "regionCode": "",
    "postalCode": "SW1A 1AA", "countryCode": "GB", "phone": "+447700900000"
  },
  "shippingAddress": null, "shippingSameAsBilling": true,
  "acceptsMarketing": false, "password": null
}
```

When `shippingSameAsBilling` is `true`, `shippingAddress` is ignored and copied from `billingAddress`. For signed-in members, `CheckoutApiController` enforces the authenticated member's canonical email (`ResolveEmailAsync`).

**Pipeline (`ICheckoutService.SaveAddressesAsync`):**

1. Validates input (`ICheckoutValidator`); returns `400 Bad Request` with `errors` dictionary (`billing.name`, `shipping.countryCode`, etc.) on failure.
2. Publishes cancelable `CheckoutAddressesChangingNotification`.
3. Updates basket addresses, syncs basket currency to shipping country if mapped, recalculates totals (`CalculateBasketAsync`), and refreshes promotional discounts (`RefreshPromotionalDiscountsAsync`).
4. Persists basket to DB, updates `HttpContext.Session` (`CurrentStep = CheckoutStep.Shipping`), and updates the storefront shipping country cookie.
5. Publishes `CheckoutAddressesChangedNotification` and records abandoned-checkout activity.
6. If `password` is supplied, calls `ICheckoutMemberService.CreateMemberAsync` and links `MemberKey` to `Customer` (failures log a warning without failing address save).

- **Responses:** `200 OK` `{ "success": true, "message": "Addresses saved successfully.", "basket": { ... } }` or `400` `{ "success": false, "message": "Validation failed.", "errors": { "billing.name": "Name is required." } }`.
- **Early capture (blur auto-save):** `POST /api/merchello/checkout/capture-email` saves email + starts abandoned-cart tracking; `POST /api/merchello/checkout/capture-address` saves partial fields (`IsPartial = true`) without recalculation.
- **Marketing & accounts:** `acceptsMarketing` saves to `CheckoutSession.AcceptsMarketing` and propagates to `Customer.AcceptsMarketing` at order creation, both `true` and `false`. Send `hasExplicitMarketingPreference: false` when the shopper did not touch the box and it is not ticked: a subscription then stays as it is. It also stays when the store does not show the box. Guest vs. member rules and digital-product account gating are covered in [Checkout Authentication](./checkout-flow.md#checkout-authentication).

### Validation & Canonical Field Names

`ICheckoutValidator` runs server-side (client validation is UX-only):

- Requires valid `email`, `billingAddress`, and per-address `name`, `addressOne`, `townCity`, and `countryCode`.
- **Postal code rules (`CheckoutValidator.PostalCodeOptionalCountries`):** `postalCode` is required by default, except for 66 ISO 3166-1 alpha-2 countries where postal codes are optional or unused (such as `AE`, `HK`, `IE`, `PA`, `QA`).
- **Locality region validation (`ValidateAddressRequestAsync`):** Queries `ILocalityCatalog.GetRegionsAsync(countryCode)` and requires either `regionCode` or `countyState` whenever the destination country defines states/provinces (returning `billing.regionCode` / `shipping.regionCode` errors).
- **Configurable fields (`CheckoutSettings`):** `BillingPhoneRequired` (default `true`) controls `billing.phone` requirement (any provided phone is format-validated); `CompanyFieldMode` (`CheckoutFieldRequirement.Hidden`, `Optional` *(default)*, or `Required`) enforces `billing.company` / `shipping.company` when set to `Required`.

```csharp
var errors = await checkoutValidator.ValidateAddressRequestAsync(request, ct); // includes locality region checks
var single = checkoutValidator.ValidateAddress(addressDto, "shipping");
var valid  = checkoutValidator.IsValidEmail("customer@example.com");
```

| C# (`AddressDto`) | JSON | Do NOT Use |
|-------------------|------|------------|
| `AddressOne` / `AddressTwo` | `addressOne` / `addressTwo` | `address1`, `line1`, `street` / `address2`, `line2` |
| `TownCity` | `townCity` | `city`, `locality` |
| `CountyState` / `RegionCode` | `countyState` / `regionCode` | `state`, `county`, `province` / `stateCode`, `provinceCode` |

### Country, Region & Address Lookup Endpoints

Shipping lists are restricted to warehouse service regions; billing lists return all locality catalog entries. Address lookup delegates to `IAddressLookupService` ([Custom Address Lookup Providers](../extending/creating-address-lookup-providers.md)) and ships with two built-in providers under **Merchello → Providers → Address Lookup**: **Google Places** (`google-places`, global coverage powered by Google Places API (New) with optional language, country allowlist, and street-address restriction) and **getAddress.io** (`getaddress`, UK postcode lookup).

| Method | Endpoint | Rate Limit | Response / Payload |
|--------|----------|------------|--------------------|
| `GET` | `/api/merchello/checkout/shipping/countries` | — | `CountryDto[]` (warehouse-serviceable) |
| `GET` | `/api/merchello/checkout/shipping/regions/{countryCode}` | — | `RegionDto[]` (warehouse-serviceable) |
| `GET` | `/api/merchello/checkout/billing/countries` | — | `CountryDto[]` (all countries) |
| `GET` | `/api/merchello/checkout/billing/regions/{countryCode}` | — | `RegionDto[]` (all regions) |
| `GET` | `/api/merchello/checkout/address-lookup/config` | — | `AddressLookupClientConfigDto` |
| `POST` | `/api/merchello/checkout/address-lookup/suggestions` | 30/min/IP (`429`) | `{ "query", "countryCode", "limit", "sessionId"? }` → `{ "success", "suggestions": [{ "id", "label", "description" }] }` |
| `POST` | `/api/merchello/checkout/address-lookup/resolve` | 20/min/IP (`429`) | `{ "id", "countryCode", "sessionId"? }` → `{ "success", "address": { "company", "addressOne", "addressTwo", "townCity", "countyState", "regionCode", "postalCode", "country", "countryCode" } }` |

## Shipping Selection

Physical basket items are split into **order groups** (by warehouse by default). Each group requires one shipping selection before payment and becomes a separate `Order` on the created invoice.

### Order Grouping

Grouping is pluggable via `IOrderGroupingStrategy` (`ExtensionManager`-discovered) and configured via `Merchello:OrderGroupingStrategy` in `appsettings.json` (default `"default-warehouse"`, which groups physical items by warehouse, splits multi-warehouse stock proportionally, and skips digital items; see [Custom Order Grouping](../extending/custom-order-grouping.md) and [Shipping Overview](../shipping/shipping-overview.md)).

```csharp
var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
var result = await checkoutService.GetOrderGroupsAsync(
    new GetOrderGroupsParameters { Basket = basket, Session = session }, ct);
// Each OrderGroup: GroupId (deterministic), GroupName, WarehouseId?, LineItems,
//                  AvailableShippingOptions, SelectedShippingOptionId
```

An empty `ShippingAddress.CountryCode` fails with `"Shipping address must have a valid country code"`. Flat-rate weight tiers recompute against final per-group package weight, then dynamic carrier quotes run sequentially (Umbraco's `EFCoreScope` uses `AsyncLocal` ambient state and disallows concurrent DB calls on one scope). Grouping publishes cancelable `OrderGroupingModifyingNotification` and `OrderGroupingNotification`.

### Flat-Rate vs. Dynamic Live-Rate Shipping

| Aspect | Flat-Rate (`flat-rate`) | Dynamic Live-Rate (FedEx, UPS, DHL Express, EasyPost, Shipmondo) |
|--------|-------------------------|------------------------------------------------------------------|
| **Pricing** | `IShippingCostResolver.ResolveBaseCost()`: `State → Country → Universal(*) → FixedCost` (+ weight tiers) | Live carrier API via `IShippingQuoteService` (`UsesLiveRates = true`), cached 10 min under `shipping-quote:` |
| **Selection key** | `so:{shippingOptionGuid}` | `dyn:{providerKey}:{serviceCode}` (e.g., `dyn:fedex:FEDEX_GROUND`, `dyn:easypost:USPS:Priority`) |
| **Visibility** | Enabled provider + destination cost | Enabled provider + `WarehouseProviderConfig` |
| **Product opt-out** | Product shipping restrictions (`AllowList`/`ExcludeList`) | `ProductRoot.AllowExternalCarrierShipping = false` skips dynamic options for the whole group |

!!! warning "Selection Key Contract"
    Never invent custom key formats: `SelectionKeyExtensions.TryParse` parses `so:{guid}`, `dyn:{provider}:{serviceCode}`, and `pickup:{warehouseId}` across validation, order creation, and fulfilment routing.

### Click & Collect (Local Pickup)

Enable **Allow local pickup** in **Merchello → Logistics → Shipping** (Simple Mode) or per warehouse under **Merchello → Logistics → Warehouses** ([Warehouses & Suppliers](../store-configuration/warehouses.md)). When at least one warehouse assigned to the active store enables local pickup, checkout automatically displays a **Ship** vs **Pick up in store** delivery toggle:

- **Switch fulfillment mode (`POST /api/merchello/checkout/fulfillment-mode`):** Pass `{ "fulfillmentMode": "pickup", "pickupWarehouseId": "<guid>" }` (or `"ship"`) to switch modes. Pickup mode selects `pickup:{warehouseId}` at `$0` shipping, calculates tax using the pickup warehouse's jurisdiction, hides the shipping address form, courier methods, delivery instructions, and express wallets, and requires the customer's billing address directly.
- **Lossless Ship ↔ Pickup address preservation:** Entering pickup mode stashes the shopper's typed shipping address and `ShippingSameAsBilling` flag in `CheckoutSession.StashedShippingAddress` / `StashedShippingSameAsBilling`, so toggling `Ship → Pickup → Ship` restores their entered delivery address cleanly without re-typing.
- **Pickup in another browser:** The basket remembers the pickup location, so a customer who goes on in another browser still collects the order. A browser in which the shopper already typed a delivery address goes on delivering, and the basket follows the browser that goes on with the checkout.
- **Order creation & 3PL guard:** Orders created with `pickup:{warehouseId}` record `Order.FulfillmentType = ShipmentType.LocalPickup`, `ShippingProviderKey = "local-pickup"`, and the store's pickup address on the invoice, and are automatically excluded from 3PL fulfilment submission (ShipBob / Supplier Direct).

### Saving Selections, Delivery Dates & Quote Protection

```csharp
var result = await checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
{
    Basket = basket,
    Session = session,
    Selections = new() { [group1Id] = "so:flat-rate-guid", [group2Id] = "dyn:fedex:FEDEX_GROUND" },
    DeliveryDates = null // optional Dictionary<Guid, DateTime>
}, ct);
```

`SaveShippingSelectionsAsync` validates selections, recalculates totals via `CalculateBasketAsync()`, refreshes promotional discounts, persists the basket to DB, saves selections/delivery dates/quotes to `HttpContext.Session`, sets `CurrentStep = CheckoutStep.Payment`, and publishes `ShippingSelectionChangedNotification`.

- **Quoted rate protection:** Client-submitted `QuotedCosts` are never trusted. Server-recorded `session.QuotedShippingCosts` honour `Math.Min(liveCost, quotedCost)` while valid (**30-minute** lifetime, matching `SelectionKey` and SHA-256 `BasketFingerprint`; see [Checkout Session](./checkout-flow.md#quoted-shipping-costs-session-timeouts)).
- **Delivery dates:** The shipping provider confirms the date and its surcharge when the selection is saved and again when the order is placed. If the provider cannot be reached when the order is placed, the date and surcharge from the saved selection apply. If it cannot be reached when the selection is saved, the shopper is asked to try again or choose another date or method.
- **Single-page initialization:** `POST /api/merchello/checkout/initialize` (`{ "countryCode": "GB", "autoSelectShipping": true }`) restores valid `previousShippingSelections` first, then auto-selects remaining groups using `Merchello:ShippingAutoSelectStrategy` (default `"cheapest"`), returning `shippingGroups`, `combinedShippingTotal`, and `formattedCombinedShippingTotal`.
- **Pre-checkout estimate (stateless):** `GET /api/merchello/storefront/basket/estimated-shipping?countryCode=GB` (`countryCode` and `regionCode` optional, falling back to the storefront location cookie) returns `displayEstimatedShipping`, `formattedDisplayEstimatedShipping`, `displayTotal`, `formattedDisplayTotal`, `displayTax`, and `groupCount`.

### Order Mapping

At order creation (`InvoiceService`), `SelectionKeyExtensions.TryParse` writes shipping metadata onto each `Order`:

| Selection Key | `Order` Fields |
|---------------|----------------|
| `so:{guid}` | `ShippingProviderKey = option.ProviderKey` (typically `"flat-rate"`), `ShippingServiceCode` from option |
| `dyn:{provider}:{serviceCode}` | `ShippingProviderKey = {provider}`, `ShippingServiceCode = {serviceCode}` |
| `pickup:{warehouseId}` | `Order.FulfillmentType = ShipmentType.LocalPickup`, `ShippingProviderKey = "local-pickup"`, `$0` shipping |
| *(Digital-only order)* | `ShippingProviderKey = "digital"`, `ShippingServiceCode = "digital"`, `ShippingServiceName = "Digital delivery"` |

Physical orders also store `ShippingServiceName`, `ShippingServiceCategory`, `QuotedShippingCost`, and `QuotedAt` to drive fulfilment service mapping (`category → default provider method → raw service code`).

## Discounts, Gift Cards & Zero-Total Checkout

`ICheckoutDiscountService` bridges the [Discount Engine](../discounts/discounts-overview.md) and in-flight baskets. Discounts persist as `LineItemType.Discount` line items with negative `Amount` values, and `Basket.Discount` is calculated exclusively by `ICheckoutService.CalculateBasketAsync()`.

| Type | Trigger | Behaviour |
|------|---------|-----------|
| **Discount codes** | Shopper enters code | Validated against rules, dual rate-limited (**15 attempts/min per IP** & **5 attempts/min per basket**), revalidated on basket changes |
| **Automatic discounts** | Basket meets rules | Re-evaluated automatically whenever basket, address, or shipping changes |
| **Google auto-discounts** | Google Shopping promotion cookie | Linked to a specific SKU on add-to-basket (replaces any prior Google auto-discount on that SKU) |

### Shareable Discount Links & Unified Promo Input

- **Shareable links:** Share `/discount/{code}` (optionally with `?redirect=/shop`) or append `?discount={code}` to any storefront URL. Merchello stores the code in a Data Protection-signed, store-scoped `HttpOnly` cookie, validates local-only redirects (blocking open redirects), strips `?discount=` via a clean redirect, and automatically applies the code as soon as the shopper's basket qualifies.
- **Unified checkout promo endpoint (`POST /api/merchello/checkout/promo-code/apply`):** Accepts `{ "code": "...", "pin": null }`, tries discount codes first, and falls back to gift cards when enabled (`appliedType: "discount" | "gift_card"`), honoring the **Hide gift card input when unused** setting in **Store Settings → Checkout → Flow & Recovery**.
- **`POST /api/merchello/checkout/discount/apply`** (`{ "code": "SAVE10" }`):
  - `200 OK` (`ApplyDiscountResponseDto`): `{ "success": true, "message": "Discount applied successfully.", "basket": { ... }, "discountDelta": 5.00, "warnings": [] }` (`discountDelta` is the absolute change in `displayDiscount`, `>= 0`).
  - `400 Bad Request`: invalid/expired code, minimum purchase not met, usage limit reached, or customer ineligible.
  - `429 Too Many Requests`: **15 attempts/min per IP** or **5 attempts/min per basket** rate limit exceeded.
- **`DELETE /api/merchello/checkout/discount/{discountId:guid}`**: Removes a promotional discount by `discountId`, refreshes automatic discounts, and returns `ApplyDiscountResponseDto` (`basket`, `discountDelta`, `warnings`).

### 1-Click Store Credit

Authenticated members holding active, PIN-free `GiftCardType.StoreCredit` cards matching the active checkout currency can apply or remove their store credit in one click without copying gift card codes:

- **`POST /api/merchello/checkout/gift-cards/apply-store-credit`** *(CSRF-protected; rate-limited **10/min/IP**)*: Optional body `{ "amount": 25.00 }` (omit to apply up to the order balance). Allocates the member's available store credit cards in **FIFO expiration order** without ever accepting or exposing raw gift card codes, and returns `GiftCardCheckoutResultDto` (including `availableStoreCredit`). Rejected when the basket contains gift card line items or when `GuestCheckoutPolicy.GuestOnly` is active.
- **`DELETE /api/merchello/checkout/gift-cards/store-credit`** *(CSRF-protected)*: Removes all account-applied store credit items from the active checkout session in one click while leaving manually entered gift cards intact.
- Both endpoints enforce **`StorefrontCsrfValidator`** (`X-Requested-With: fetch` or `X-Merchello-Csrf` plus trusted `Origin`). If a shopper signs out or switches currency, Merchello automatically prunes foreign-account or mismatched-currency store credit from the session.

### `ICheckoutDiscountService` Usage

```csharp
// Apply code (publishes cancelable DiscountCodeApplyingNotification + DiscountCodeAppliedNotification)
var apply = await checkoutDiscountService.ApplyDiscountCodeAsync(
    basket, "SAVE10", countryCode: basket.ShippingAddress?.CountryCode, ct);

// Remove by promotional DiscountId or discount LineItem.Id
await checkoutDiscountService.RemovePromotionalDiscountAsync(basket, discountId, null, ct);
await checkoutDiscountService.RemoveDiscountFromBasketAsync(basket, discountLineItemId, null, ct);

// Revalidate code + automatic discounts & combination rules (called automatically by CheckoutService)
var refreshed = await checkoutDiscountService.RefreshPromotionalDiscountsAsync(basket, null, ct);
var updated   = await checkoutDiscountService.RefreshAutomaticDiscountsAsync(basket, null, ct); // compatibility wrapper

// Preview applicable automatic discounts without mutating the basket
var applicable = await checkoutDiscountService.GetApplicableAutomaticDiscountsAsync(basket, ct);
// ApplicableDiscount: Discount, CalculatedAmount, CanCombine
```

**Google Auto-Discounts & Custom Line Items:** `StorefrontApiController.AddToBasket` calls `ApplyGoogleAutoDiscountAsync` automatically when middleware sets `HttpContext.Items["MerchelloGoogleAutoDiscount"]` (unexpired `CheckoutExpiryUtc` and `OfferId == ProductId`; see [Product Feeds & Google Auto Discount](../product-feeds/product-feeds-overview.md)).

```csharp
await checkoutDiscountService.ApplyGoogleAutoDiscountAsync(new ApplyGoogleAutoDiscountParameters
{
    Basket = basket, LinkedSku = "TSHIRT-RED-L", DiscountPercentage = 15,
    DiscountCode = "GOOGLE15", OfferId = "product-guid", CountryCode = basket.ShippingAddress?.CountryCode
}, ct);

// Custom discount line item (Amount is positive; stored negative on the line item)
await checkoutDiscountService.AddDiscountToBasketAsync(new AddDiscountToBasketParameters
{
    Basket = basket, Amount = 10.00m, DiscountValueType = DiscountValueType.FixedAmount,
    LinkedSku = null, Name = "VIP Credit", Reason = "Manual adjustment",
    CountryCode = basket.ShippingAddress?.CountryCode
}, ct);
```

### Discount Lifecycle, Gift Cards & Zero-Total Orders

1. **Add to basket:** Applies any active Google auto-discount and evaluates automatic discounts.
2. **Save addresses / shipping:** `RefreshPromotionalDiscountsAsync` re-evaluates location-, warehouse-, and shipping-dependent rules (e.g. `FreeShipping`). If a change invalidates an applied discount (e.g. dropping below `MinimumPurchaseAmount` or hitting a stacking conflict), Merchello removes it and returns a warning.
3. **Order creation:** Discount line items copy onto the invoice/orders (product-linked discounts follow their parent SKU) and usage counts record atomically.
4. **Gift cards & zero-total checkout:** Store-credit/gift-card redemptions ([Gift Cards](../products/gift-cards.md)) or 100% discounts that reduce the payable balance to `0` complete without external payment collection using the built-in **Gift Card** or **Zero-Value (No Payment Required)** payment providers ([Payment Providers](../payments/payment-providers.md)).

## Related Guides

- [Checkout Flow, Session & Authentication](./checkout-flow.md): lifecycle, `CheckoutSession`, timeouts, and member auth
- [Shipping Overview](../shipping/shipping-overview.md) & [Dynamic Shipping Providers](../shipping/dynamic-shipping-providers.md): flat-rate rules, order grouping, and live carriers
- [Shipping Tax](../tax/shipping-tax.md) & [Fulfilment Overview](../fulfilment/fulfilment-overview.md): shipping tax calculation and 3PL mapping
- [Discount Engine](../discounts/discounts-overview.md) & [Gift Cards](../products/gift-cards.md): BOGO, stacking rules, segments, and gift card redemption
