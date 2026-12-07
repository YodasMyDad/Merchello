---
description: Enable card and wallet vaulting, build a My Account Add Card flow, and charge saved payment methods during checkout or off-session.
---

# Saved Payment Methods (Vaulting)

Saved payment methods vault card and wallet credentials directly at the payment provider — Merchello stores only provider tokens and safe display metadata (provider alias, card brand, last 4 digits, expiry, display label, and customer consent fields), never raw card numbers or CVVs.

Service interface: [`ISavedPaymentMethodService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/ISavedPaymentMethodService.cs).

## Supported Providers

Vaulting is opt-in per provider. Only **Stripe**, **PayPal**, and **Braintree** currently support vaulting:

| Provider | Vaulting Supported | `RequiresProviderCustomerId` |
|----------|--------------------|------------------------------|
| **Stripe** | Yes | Yes (creates Stripe Customer) |
| **PayPal** | Yes | No (standalone vault tokens) |
| **Braintree** | Yes | Yes (creates Braintree Customer) |
| **WorldPay** | No | N/A |
| **Amazon Pay** | No | N/A |
| **Mollie** | No | N/A |
| **Quickpay** | No | N/A |
| **Revolut** | No | N/A |
| **Shop Pay** | No | N/A |
| **Manual** | No | N/A |

## Enabling Vaulting in the Backoffice

1. Open **Merchello > Providers > Payments**.
2. Click **Configure** on a supported provider (**Stripe**, **PayPal**, or **Braintree**).
3. Toggle **Enable Card Vaulting** (`IsVaultingEnabled = true`) and save.
4. *(Optional)* Click **Test** on the provider card and open the **Vault** tab to verify setup-session creation, token confirmation, and off-session test charges in sandbox mode.

!!! note "Member authentication required"
    Only signed-in Umbraco members can save or reuse payment methods. Guest checkouts ignore `savePaymentMethod: true` and cannot call `/api/merchello/storefront/payment-methods/*`.

## Saving Methods During Checkout

Pass `savePaymentMethod: true` in [`InitiatePaymentDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Dtos/InitiatePaymentDto.cs) to `POST /api/merchello/checkout/pay`:

```json
{
  "providerAlias": "stripe",
  "methodAlias": "cards-elements",
  "returnUrl": "/checkout/return",
  "cancelUrl": "/checkout/cancel",
  "savePaymentMethod": true
}
```

When the customer is authenticated and the selected provider has `SupportsVaultedPayments` and `IsVaultingEnabled = true`, Merchello configures the session for future off-session use. On successful payment, `ISavedPaymentMethodService.SaveFromCheckoutAsync()` persists the token reference, display metadata, and `ConsentDateUtc` / `ConsentIpAddress`.

## Building a "My Account > Add Card" Flow

To let signed-in customers save a card or wallet outside checkout, wire a three-step browser flow against [`StorefrontSavedPaymentMethodsController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontSavedPaymentMethodsController.cs) so card details never touch your server:

```text
Browser (My Account)                 Merchello API                         Payment Provider
        │                                  │                                      │
        ├─ 1. POST /payment-methods/setup ─►── CreateVaultSetupSessionAsync ──────►
        ◄─ { setupSessionId, clientSecret, sdkConfig / redirectUrl } ─────────────┤
        │                                                                         │
        ├─ 2. Mount provider SDK (e.g. Stripe Elements / Braintree) ─────────────►
        │     Customer enters card; provider returns paymentMethodToken           │
        ◄───────────────────────── token / verified setup ────────────────────────┤
        │                                  │                                      │
        ├─ 3. POST /payment-methods/confirm ►── ConfirmVaultSetupAsync ──────────►
        ◄─ { success: true, paymentMethod: StorefrontSavedMethodDto } ────────────┤
```

### Step 1: Create Setup Session

`POST /api/merchello/storefront/payment-methods/setup`

```json
{
  "providerAlias": "stripe",
  "methodAlias": "cards-elements",
  "returnUrl": "/account/payment-methods",
  "cancelUrl": "/account/payment-methods"
}
```

Returns [`VaultSetupResponseDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Dtos/VaultSetupResponseDto.cs): `{ success, setupSessionId, clientSecret, redirectUrl, providerCustomerId, sdkConfig, errorMessage }`.

### Step 2: Mount the Provider SDK (or Redirect) in the Browser

Between `/setup` and `/confirm`, your frontend hands off card/wallet collection to the provider:

- **Stripe:** Initialize `Stripe(sdkConfig.publishableKey)`, mount Elements with `clientSecret`, and call `stripe.confirmSetup()` to obtain the `paymentMethod` ID (`pm_*`).
- **Braintree:** Initialize the Braintree Web SDK with `clientSecret` (client token), tokenize the card in Hosted Fields or Drop-in, and read the returned payment method nonce.
- **PayPal:** Redirect the buyer to `redirectUrl` (or launch the PayPal vault approval flow) and capture the returned setup token on `returnUrl`.

### Step 3: Confirm Setup

Post the provider's returned token or session reference back to Merchello to verify and persist the vaulted method:

`POST /api/merchello/storefront/payment-methods/confirm`

```json
{
  "providerAlias": "stripe",
  "setupSessionId": "seti_...",
  "paymentMethodToken": "pm_...",
  "providerCustomerId": "cus_...",
  "setAsDefault": true
}
```

Returns `{ "success": true, "paymentMethod": StorefrontSavedMethodDto }`.

## Using Saved Methods at Checkout

1. `GET /api/merchello/checkout/payment-options` returns [`CheckoutPaymentOptionsDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Dtos/CheckoutPaymentOptionsDto.cs) containing active `providers`, the logged-in customer's `savedPaymentMethods` (filtered to enabled vaulting providers), `hasSavedPaymentMethods`, and `canSavePaymentMethods`.
2. Pay off-session (no CVV required) by posting [`ProcessSavedPaymentMethodDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Dtos/ProcessSavedPaymentMethodDto.cs) to `POST /api/merchello/checkout/process-saved-payment`:

```json
{
  "invoiceId": "7d2a...",
  "savedPaymentMethodId": "8e3c...",
  "idempotencyKey": "order-123-retry-1"
}
```

`invoiceId` is **optional** — omit it (or pass `null`) and Merchello validates the active basket, checkout session, and stock and automatically creates or reuses an unpaid invoice in a single call. Checkout verifies member authentication (`401`), method ownership (`403`), invoice ownership (`403`), and card expiry (`400`), charges the provider, records the `Payment` with `IdempotencyKey`, and returns `ProcessPaymentResultDto` (including `hasPostPurchaseOffers` for SPA post-purchase routing).

## API Endpoints

### Storefront API (`/api/merchello/storefront/payment-methods`)

All routes are included in the `merchello-storefront` OpenAPI document, require member authentication (`401` JSON if anonymous — pass `credentials: "include"` from browser/SPA clients), and enforce ownership against the signed-in customer. See also [Storefront API](../api/storefront-api.md#saved-payment-methods).

| Endpoint | Purpose |
|----------|---------|
| `GET /` | List the current customer's saved methods (`StorefrontSavedMethodDto[]`) |
| `POST /setup` | Start a standalone vault setup session (`VaultSetupRequestDto`) |
| `POST /confirm` | Confirm setup and save the method (`VaultConfirmRequestDto`) |
| `POST /{id}/set-default` | Mark a saved method as default |
| `DELETE /{id}` | Delete from provider (Stripe/PayPal/Braintree) and Merchello DB |
| `GET /providers` | List enabled providers with vaulting turned on |

Example `StorefrontSavedMethodDto`:

```json
{
  "id": "...",
  "providerAlias": "stripe",
  "methodType": 0,
  "cardBrand": "Visa",
  "last4": "4242",
  "expiryFormatted": "12/28",
  "isExpired": false,
  "displayLabel": "Visa ending in 4242",
  "isDefault": true,
  "iconHtml": "<svg>...</svg>"
}
```

`methodType` (`SavedPaymentMethodType`) serializes as an integer: `0` (`Card`), `1` (`PayPal`), `2` (`BankAccount`), `3` (`Other`).

### Backoffice API (`/umbraco/api/v1`)

Exposed by [`SavedPaymentMethodsApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/SavedPaymentMethodsApiController.cs):

| Endpoint | Purpose |
|----------|---------|
| `GET /customers/{customerId}/saved-payment-methods` | List saved methods for a customer (`SavedPaymentMethodListItemDto[]`) |
| `GET /saved-payment-methods/{id}` | Get full method details including consent timestamps (`SavedPaymentMethodDetailDto`) |
| `POST /saved-payment-methods/{id}/set-default` | Set customer's default method |
| `DELETE /saved-payment-methods/{id}` | Delete from provider and database |

## ISavedPaymentMethodService Reference

| Method | Purpose |
|--------|---------|
| `GetCustomerPaymentMethodsAsync(customerId)` | List saved methods ordered by default, then newest |
| `GetPaymentMethodAsync(id)` | Load a saved method by ID |
| `GetDefaultPaymentMethodAsync(customerId)` | Get the customer's default method |
| `CreateSetupSessionAsync(parameters)` | Create a provider vault setup session |
| `ConfirmSetupAsync(parameters)` | Confirm vault setup and save the method |
| `SaveFromCheckoutAsync(parameters)` | Save a method captured during checkout |
| `SetDefaultAsync(id)` | Set default and clear prior defaults for that customer |
| `DeleteAsync(id)` | Delete from provider (best-effort) and database |
| `ChargeAsync(parameters)` | Charge a saved method off-session via provider |
| `GetOrCreateProviderCustomerIdAsync(customerId, alias)` | Return existing `ProviderCustomerId` for this customer/provider, or `null` if not yet created |

## Off-Session Charging

Use `ChargeAsync` for post-purchase upsells, repeat orders, or renewals via [`ChargeSavedMethodParameters`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Parameters/ChargeSavedMethodParameters.cs):

```csharp
var result = await savedPaymentMethodService.ChargeAsync(
    new ChargeSavedMethodParameters
    {
        InvoiceId = invoiceId,               // required; currency comes from Invoice.CurrencyCode
        SavedPaymentMethodId = methodId,     // required
        Amount = 29.99m,                     // null charges Invoice.Total (pass explicit amount for partial balances)
        Description = "Monthly renewal",
        IdempotencyKey = "sub-2026-04-1"     // recommended to prevent duplicate charges
    },
    ct);
```

!!! warning "Direct caller responsibilities"
    `ISavedPaymentMethodService.ChargeAsync()` charges the provider and returns `CrudResult<PaymentResult>` — it does **not** verify `savedMethod.CustomerId == invoice.CustomerId` or persist the `Payment` row. Direct callers (outside checkout) must verify customer ownership first and call `IPaymentService.RecordPaymentAsync()` after a successful charge.

## Security

- **Ownership checks:** Storefront endpoints verify `method.CustomerId == currentCustomer.Id`; checkout also verifies invoice ownership.
- **Authentication:** Storefront endpoints return `401 Unauthorized` for anonymous requests.
- **Consent tracking:** `ConsentDateUtc` and `ConsentIpAddress` are recorded when a method is saved.
- **Expiry detection:** Cards are flagged `IsExpired = true` once UTC time reaches the first day of the month after `ExpiryMonth`/`ExpiryYear`.
- **Idempotency:** Always pass `IdempotencyKey` on saved-method charges so retries are safe (see [Idempotency and Deduplication](payment-system-overview.md#idempotency-and-deduplication)).

## Next Steps

- [Payment System Overview](payment-system-overview.md) — checkout payment lifecycle and idempotency
- [Built-in Payment Providers](payment-providers.md) — configuring Stripe, PayPal, and Braintree
- [Storefront API](../api/storefront-api.md#saved-payment-methods) — full endpoint request/response reference
