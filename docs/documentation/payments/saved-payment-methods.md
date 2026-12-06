# Saved Payment Methods (Vaulting)

Saved payment methods vault card and wallet credentials at the payment provider — Merchello stores only provider tokens and display metadata (provider alias, card brand, last 4 digits, expiry, display label, and consent fields), never full card numbers or CVVs.

Service interface: [`ISavedPaymentMethodService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/ISavedPaymentMethodService.cs). Internal wiring: [Checkout & Payments Architecture](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/subsystems/checkout-and-payments.md).

## Supported Providers

Enable vaulting per provider via **Enable Card Vaulting** in the provider's backoffice settings.

| Provider | Vaulting | `RequiresProviderCustomerId` |
|----------|----------|------------------------------|
| Stripe | Yes | Yes (creates Stripe Customer) |
| PayPal | Yes | No (standalone vault tokens) |
| Braintree | Yes | Yes (creates Braintree Customer) |
| WorldPay | No | N/A |
| Amazon Pay | No | N/A |
| Manual | No | N/A |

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

Vaulting during checkout requires an authenticated member and a provider with `SupportsVaultedPayments` and `IsVaultingEnabled = true` (otherwise `savePaymentMethod` is ignored). On successful payment, `ISavedPaymentMethodService.SaveFromCheckoutAsync()` persists the token reference, display metadata, and `ConsentDateUtc` / `ConsentIpAddress`.

## Standalone Vault Setup

Customers can add payment methods from an account page via a two-step flow on [`StorefrontSavedPaymentMethodsController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontSavedPaymentMethodsController.cs):

### 1. Create Setup Session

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

### 2. Confirm Setup

After the customer completes the provider SDK or redirect flow, confirm and persist:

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
2. Pay off-session (no CVV) by posting [`ProcessSavedPaymentMethodDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Dtos/ProcessSavedPaymentMethodDto.cs) to `POST /api/merchello/checkout/process-saved-payment`:

```json
{
  "invoiceId": "7d2a...",
  "savedPaymentMethodId": "8e3c...",
  "idempotencyKey": "order-123-retry-1"
}
```

Checkout verifies member authentication (`401`), method ownership (`403`), invoice ownership (`403`), and expiry (`400`), charges the provider, and records the `Payment` with `IdempotencyKey`.

## API Endpoints

### Storefront API (`/api/merchello/storefront/payment-methods`)

All routes require member authentication (`401` if anonymous) and enforce ownership against the signed-in customer.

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
  "methodType": "Card",
  "cardBrand": "Visa",
  "last4": "4242",
  "expiryFormatted": "12/28",
  "isExpired": false,
  "displayLabel": "Visa ending in 4242",
  "isDefault": true,
  "iconHtml": "<svg>...</svg>"
}
```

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
    `ISavedPaymentMethodService.ChargeAsync()` charges the provider and returns `CrudResult<PaymentResult>` — it does **not** verify `savedMethod.CustomerId == invoice.CustomerId` or persist the `Payment` row. Direct callers (outside checkout) must check customer ownership first and call `IPaymentService.RecordPaymentAsync()` after a successful charge.

## Security

- **Ownership checks:** Storefront endpoints verify `method.CustomerId == currentCustomer.Id`; checkout also verifies invoice ownership.
- **Authentication:** Storefront endpoints return `401 Unauthorized` for anonymous requests.
- **Consent tracking:** `ConsentDateUtc` and `ConsentIpAddress` are recorded when a method is saved.
- **Expiry detection:** Cards are flagged `IsExpired = true` once UTC time reaches the first day of the month after `ExpiryMonth`/`ExpiryYear`.
- **Idempotency:** Supply `IdempotencyKey` on saved-method charges to make retries safe (see [Idempotency & Dedupe](payment-system-overview.md#idempotency-dedupe-invariant)).
