---
description: Capture customer email, billing and shipping addresses, and trigger destination-based tax, shipping, and discount recalculations.
---

# Checkout Addresses

Captures customer email, billing/shipping addresses, marketing opt-in, and optional account creation. Saving addresses triggers basket recalculation because tax rates, shipping options, currency mapping, and automatic discounts can depend on the destination.

Source: [CheckoutApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) · [ICheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) · [ICheckoutValidator.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutValidator.cs)

## Saving Addresses — `POST /api/merchello/checkout/addresses`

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
2. Publishes cancelable `CheckoutAddressesChangingNotification` (handlers may modify or cancel).
3. Updates basket addresses, syncs basket currency to shipping country if mapped, recalculates totals (`CalculateBasketAsync`), and refreshes promotional discounts (`RefreshPromotionalDiscountsAsync`).
4. Persists basket to DB, updates `HttpContext.Session`, sets `CurrentStep = CheckoutStep.Shipping`, and updates the storefront shipping country cookie.
5. Publishes `CheckoutAddressesChangedNotification` and records abandoned-checkout activity.
6. If `password` is supplied, calls `ICheckoutMemberService.CreateMemberAsync` and links `MemberKey` to the `Customer` (failures log a warning without failing address save).

**Responses:** `200 OK` `{ "success": true, "message": "Addresses saved successfully.", "basket": { ... } }` or `400` `{ "success": false, "message": "Validation failed.", "errors": { "billing.name": "Name is required." } }`.

**Early capture (blur auto-save):** `POST /api/merchello/checkout/capture-email` saves email + starts abandoned-cart tracking; `POST /api/merchello/checkout/capture-address` saves partial address fields (`IsPartial = true`) without recalculation.

## Validation & Canonical Field Names

`ICheckoutValidator` runs server-side (client validation is UX-only):

- Required on request: `email` (valid format) and `billingAddress`.
- Required per address (`billing.*` / `shipping.*`): `name`, `addressOne`, `townCity`, `countryCode`, `postalCode`.
- Phone: `billing.phone` is required when `CheckoutSettings.BillingPhoneRequired` is `true` (default); any provided phone is format-validated.

```csharp
var errors = checkoutValidator.ValidateAddressRequest(request);
var single = checkoutValidator.ValidateAddress(addressDto, "shipping");
var valid  = checkoutValidator.IsValidEmail("customer@example.com");
```

Use canonical `AddressDto` property names across C#, JSON, and JS:

| C# | JSON | Do NOT Use |
|----|------|------------|
| `AddressOne` / `AddressTwo` | `addressOne` / `addressTwo` | `address1`, `line1`, `street` / `address2`, `line2` |
| `TownCity` | `townCity` | `city`, `locality` |
| `CountyState` / `RegionCode` | `countyState` / `regionCode` | `state`, `county`, `province` / `stateCode`, `provinceCode` |

## Country, Region & Address Lookup Endpoints

Shipping lists are restricted to warehouse service regions; billing lists return all locality catalog entries. Address lookup delegates to `IAddressLookupService` ([Custom Address Lookup Providers](../extending/creating-address-lookup-providers.md)).

| Method | Endpoint | Rate Limit | Response / Payload |
|--------|----------|------------|--------------------|
| `GET` | `/api/merchello/checkout/shipping/countries` | — | `CountryDto[]` (warehouse-serviceable) |
| `GET` | `/api/merchello/checkout/shipping/regions/{countryCode}` | — | `RegionDto[]` (warehouse-serviceable) |
| `GET` | `/api/merchello/checkout/billing/countries` | — | `CountryDto[]` (all countries) |
| `GET` | `/api/merchello/checkout/billing/regions/{countryCode}` | — | `RegionDto[]` (all regions) |
| `GET` | `/api/merchello/checkout/address-lookup/config` | — | `AddressLookupClientConfigDto` |
| `POST` | `/api/merchello/checkout/address-lookup/suggestions` | 30/min/IP (`429`) | `{ "query", "countryCode", "limit", "sessionId"? }` → `{ "success", "suggestions": [{ "id", "label", "description" }] }` |
| `POST` | `/api/merchello/checkout/address-lookup/resolve` | 20/min/IP (`429`) | `{ "id", "countryCode", "sessionId"? }` → `{ "success", "address": { "company", "addressOne", "addressTwo", "townCity", "countyState", "regionCode", "postalCode", "country", "countryCode" } }` |

## Marketing Opt-In & Guest Checkout

- **Marketing opt-in:** `acceptsMarketing` is saved to `CheckoutSession.AcceptsMarketing` and propagated to `Customer.AcceptsMarketing` at order creation (opting in upgrades an existing `false` customer to `true`).
- **Guest vs account:** Physical orders require only an email; providing `password` creates or password-verifies an Umbraco member. Digital products always require an account ([Checkout Authentication](checkout-authentication.md)).
