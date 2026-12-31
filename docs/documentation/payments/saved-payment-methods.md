---
description: Enable card and wallet vaulting, build a My Account Add Card flow, and charge saved payment methods during checkout or off-session.
---

# Saved Payment Methods (Vaulting)

Merchello vaults cards and wallets directly at the payment provider, storing only provider tokens, safe display metadata (provider alias, card brand, last 4, expiry, label), and customer consent timestamps/IP—never raw PANs or CVVs.

Service interface: [`ISavedPaymentMethodService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/ISavedPaymentMethodService.cs).

## Supported Providers (All 18 Providers)

Vaulting is opt-in per provider (**Merchello → Configuration → Providers → Payments → Configure → Enable Card Vaulting / `IsVaultingEnabled = true`**; test via the **Vault** tab). These same three providers also implement `ISubscriptionPaymentProvider`:

| Provider | Vaulting | `RequiresProviderCustomerId` |
|----------|----------|------------------------------|
| **Stripe** | Yes | Yes (creates Stripe Customer) |
| **PayPal** | Yes | No (standalone vault tokens) |
| **Braintree** | Yes | Yes (creates Braintree Customer) |
| **All other 15 providers** *(WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, TrueLayer, Gift Card, Zero-Value, Manual)* | **No** | N/A |

!!! note "PayPal: allow saved accounts at PayPal first"
    1. **The app:** in the [PayPal Developer Dashboard](https://developer.paypal.com/dashboard/applications) open the app whose client ID you use, and select **Accept payments > Advanced options > Vault**. Sandbox and live are separate.
    2. **The business account:** PayPal must approve it. In your PayPal account open **Account Settings > Payment Preferences > Save PayPal and Venmo payment methods** and select **Get Started**.

    Without the approval PayPal refuses to save. A shopper who asked for it can still pay, but nothing is saved, and the log has a warning. A subscription that needs the saved account for its renewals cannot be bought with PayPal then.

    PayPal can also take a payment and confirm the saved account only later. Merchello does not add such an account to the customer; the customer can add it in the account portal.

!!! note "Member authentication & CSRF protection required"
    Only signed-in Umbraco members can save or reuse methods. At checkout the order must also belong to the member's own customer: an order gets its customer from the email address when the member has none, so it can be somebody else's. Guest checkouts ignore `savePaymentMethod: true` and receive `401` from `/api/merchello/storefront/payment-methods/*`. Every mutating request (`POST /setup`, `POST /confirm`, `POST /{id}/set-default`, `DELETE /{id}`) also requires `X-Requested-With: fetch` (or `XMLHttpRequest`) or `X-Merchello-Csrf: 1` from a trusted same-origin, Store Website URL, or credentialed CORS origin (`403` otherwise); `<merchello-account-portal>` sends this header automatically.

!!! note "Custom providers and code"
    `CustomerId` on `PaymentRequest` and `ProcessPaymentRequest` says whose record at the provider to use. It is the customer when the account holder is signed in, the **invoice ID** when a payment method is kept only for the renewals of a subscription bought by somebody else, and `null` otherwise. Do not look a provider customer up by email address. Your own calls to `IPaymentService.CreatePaymentSessionAsync` need `SignedInCustomerId` to save a method for the customer. A provider can set `VaultConfirmResult.IsForOrderOnly` when a method must not be saved in an account. When `PaymentRequest.IsSavingOptional` is `true` and your gateway refuses to save, create the session again without saving, so that the shopper can still pay.

## Saving During Checkout vs. "My Account → Add Card"

- **During checkout & card deduplication:** Pass `"savePaymentMethod": true` on `InitiatePaymentDto` (`POST /api/merchello/checkout/pay`). On success, `ISavedPaymentMethodService.SaveFromCheckoutAsync()` persists the token and `ConsentDateUtc`/`ConsentIpAddress`. Re-saving a card the customer has already vaulted (matched within the same customer, store scope, provider, and method type via `fingerprint` for Stripe or `uniqueNumberIdentifier` for Braintree in `VaultConfirmResult.ExtendedData`) updates the existing record to point at the newest `ProviderMethodId` instead of creating a duplicate. Earlier provider tokens are **not** immediately revoked so provider-side subscriptions can continue billing; instead, they are retained in `ExtendedData["merchello:supersededProviderMethodIds"]` (up to 25 tokens) and revoked alongside the active token whenever the record is deleted (`DeleteAsync()`) or during GDPR customer erasure. Custom providers wanting deduplication should return `fingerprint` or `uniqueNumberIdentifier` in `VaultConfirmResult.ExtendedData`.
- **Standalone "My Account → Add Card" flow** ([`StorefrontSavedPaymentMethodsController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontSavedPaymentMethodsController.cs)) — wired out of the box in the `<merchello-account-portal>` **Saved Cards** tab (add via Stripe SetupIntent, Braintree Drop-in, PayPal Vault redirect, or custom providers; set default; inline-confirmed delete):

```text
Browser (My Account)                 Merchello API                         Payment Provider
        ├─ 1. POST /payment-methods/setup ─►── CreateVaultSetupSessionAsync ──────►
        ◄─ { setupSessionId, clientSecret, sdkConfig / redirectUrl } ─────────────┤
        ├─ 2. Mount provider SDK (Stripe Elements / Braintree / PayPal redirect) ─►
        ◄───────────────────────── token / verified setup ────────────────────────┤
        ├─ 3. POST /payment-methods/confirm ►── ConfirmVaultSetupAsync ──────────►
        ◄─ { success: true, paymentMethod: StorefrontSavedMethodDto } ────────────┤
```

1. **`POST /api/merchello/storefront/payment-methods/setup`**: `{ "providerAlias": "stripe", "methodAlias": "cards-elements", "returnUrl": "/account/payment-methods", "cancelUrl": "/account/payment-methods" }` → `VaultSetupResponseDto` (`success`, `setupSessionId`, `clientSecret`, `redirectUrl`, `providerCustomerId`, `sdkConfig`, `errorMessage`).
2. **Collect token in browser:** **Stripe** mounts Elements with `clientSecret` and calls `stripe.confirmSetup()` (`pm_*`); **Braintree** tokenizes via Web SDK client token (`clientSecret`) to get a nonce; **PayPal** redirects to `redirectUrl` and captures the setup token on `returnUrl`.
3. **`POST /api/merchello/storefront/payment-methods/confirm`**: `{ "providerAlias": "stripe", "setupSessionId": "seti_...", "paymentMethodToken": "pm_...", "providerCustomerId": "cus_...", "setAsDefault": true }` → `{ "success": true, "paymentMethod": StorefrontSavedMethodDto }`.

## Paying with Saved Methods at Checkout

1. `GET /api/merchello/checkout/payment-options` (`CheckoutPaymentOptionsDto`) returns `providers`, `savedPaymentMethods` (filtered to enabled vaulting providers), `hasSavedPaymentMethods`, and `canSavePaymentMethods`.
2. `POST /api/merchello/checkout/process-saved-payment` (`ProcessSavedPaymentMethodDto`: `{ "invoiceId": null, "savedPaymentMethodId": "...", "idempotencyKey": "order-123-retry-1" }`):
   - `invoiceId` is **optional** (omitting it validates basket/session/stock and creates/reuses an unpaid invoice in one call).
   - Verifies member auth (`401`), method & invoice ownership (`403`), and expiry (`400`), charges off-session, records `Payment` with `IdempotencyKey`, and returns `ProcessPaymentResultDto` (including `hasPostPurchaseOffers`).
   - Send the same `idempotencyKey` when you retry after `status: "unconfirmed"`, a `500` or a lost connection. See [Unconfirmed payments](payment-system-overview.md#unconfirmed-payments).

## API Endpoints & `ISavedPaymentMethodService`

- **Storefront (`/api/merchello/storefront/payment-methods`, member-auth `credentials: "include"`, full schemas in [Storefront API](../api/storefront-api.md#saved-payment-methods-apimerchellostorefrontpayment-methods)):** `GET /` (`StorefrontSavedMethodDto[]`: `id`, `providerAlias`, `methodType` [`0`=Card, `1`=PayPal, `2`=BankAccount, `3`=Other], `cardBrand`, `last4`, `expiryFormatted`, `isExpired`, `displayLabel`, `isDefault`, `iconHtml`), `POST /setup`, `POST /confirm`, `POST /{id}/set-default`, `DELETE /{id}` (revokes active + superseded provider tokens and deletes from DB), `GET /providers`.
- **Backoffice (`/umbraco/api/v1`, [`SavedPaymentMethodsApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/SavedPaymentMethodsApiController.cs) & [`CustomersApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CustomersApiController.cs)):**
  - `GET /customers/{customerId}/saved-payment-methods` & `GET /saved-payment-methods/{id}` *(requires `Merchello.Customers.Read` / `CustomersRead`)*
  - `POST /saved-payment-methods/{id}/set-default` *(requires `Merchello.Customers.Write` / `CustomersWrite`)*
  - `DELETE /saved-payment-methods/{id}` **and** `DELETE /customers/{id}/payment-methods/{paymentMethodId}` *(both require `Merchello.Customers.Erase` / `CustomersErase`)*
- **`ISavedPaymentMethodService`:** `GetCustomerPaymentMethodsAsync`, `GetPaymentMethodAsync`, `GetDefaultPaymentMethodAsync`, `CreateSetupSessionAsync`, `ConfirmSetupAsync`, `SaveFromCheckoutAsync`, `SetDefaultAsync`, `DeleteAsync`, `ChargeAsync`, `GetOrCreateProviderCustomerIdAsync`.

## Off-Session Charging & Security

```csharp
var result = await savedPaymentMethodService.ChargeAsync(new ChargeSavedMethodParameters
{
    InvoiceId = invoiceId, SavedPaymentMethodId = methodId,
    Amount = 29.99m, // null charges Invoice.Total
    Description = "Monthly renewal", IdempotencyKey = "sub-2026-04-1"
}, ct);
```

!!! warning "Direct caller responsibilities"
    `ChargeAsync()` returns `CrudResult<PaymentResult>` without checking `savedMethod.CustomerId == invoice.CustomerId` or persisting the `Payment` row. Direct callers (outside checkout) must verify ownership first and call `IPaymentService.RecordPaymentAsync()` on success.

- **Security:** Enforces `method.CustomerId == currentCustomer.Id` (plus invoice ownership in checkout), returns `401` for anonymous requests, records `ConsentDateUtc`/`ConsentIpAddress`, flags `IsExpired = true` at 00:00 UTC on the first day of the month after `ExpiryMonth`/`ExpiryYear`, and requires `IdempotencyKey` on charges ([Idempotency](payment-system-overview.md#idempotency-webhooks-capture-void)).

## Next Steps

- [Payment System Overview](payment-system-overview.md) · [Built-in Payment Providers](payment-providers.md) · [Storefront & Basket API](../api/storefront-api.md#saved-payment-methods-apimerchellostorefrontpayment-methods) · [Subscriptions](../products/subscriptions.md)
