---
description: Support guest checkout, Umbraco member sign-in, inline account creation, digital product account gating, password resets, and anti-brute-force rate limits in Merchello checkout.
---

# Checkout Authentication

Merchello wraps Umbraco's member system (`IMemberManager`, `IMemberSignInManager`) via `ICheckoutMemberService` to support guest checkout, existing member sign-in, inline account creation, password rule validation, and password resets right inside checkout.

Sources: [ICheckoutMemberService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutMemberService.cs) · [CheckoutMemberService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Services/CheckoutMemberService.cs) · [CheckoutApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) · [CheckoutPasswordResetController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPasswordResetController.cs)

## Shopper Account States

- **Guest:** Email only — a `Customer` record is auto-created at invoice creation without an Umbraco member.
- **Sign in:** Authenticates an existing Umbraco member via `POST /api/merchello/checkout/sign-in`, links `MemberKey` onto `Customer`, and immediately merges any anonymous cookie basket into the customer's basket.
- **Inline sign up:** Including `password` in `POST /api/merchello/checkout/addresses` creates (or password-verifies) an Umbraco member, assigns `DefaultMemberGroup`, signs them in, and links `MemberKey` onto `Customer`.

!!! warning "Digital products require an account"
    When a basket contains any digital product, guest checkout is disabled (`CheckoutViewModel.HasDigitalProducts = true`). This is enforced server-side via `ICheckoutService.BasketHasDigitalProductsAsync()` in both `InitializeCheckoutAsync` and `InitiatePaymentAsync`.

## API Endpoints (`/api/merchello/checkout`)

| Method | Endpoint | Rate Limit | Request & Behaviour |
|--------|----------|------------|---------------------|
| `POST` | `/check-email` | None (no DB lookup) | `{ "email" }` → unconditionally returns `200 OK` `{ "hasExistingAccount": false }` (anti-enumeration) |
| `POST` | `/validate-password` | — | `{ "password" }` → validates against Umbraco Identity rules → `{ "isValid", "errors" }` |
| `POST` | `/sign-in` | **30 / 5 min / IP** & **10 / 5 min / IP+email** (`429`) + lockout | `{ "email", "password" }` → signs in with `lockoutOnFailure: true`, links `MemberKey` to `Customer`, merges guest basket, returns `SignInResultDto` (`failedAttempts`, `showForgotPassword` once `>= 3`) |
| `POST` | `/sign-out` | — | Signs out member and deletes `Merchello.ConfirmationToken` cookie → `{ "success": true }` |
| `POST` | `/addresses` | — | `SaveAddressesRequestDto` with optional `password` → ensures `DefaultMemberGroup`, creates or verifies member (`DefaultMemberTypeAlias`), signs in, and links `MemberKey` to `Customer` |
| `POST` | `/forgot-password` | **5 / 15 min / IP** (returns `200`) | `{ "email", "resetBaseUrl"? }` → always returns `200 OK` (`ForgotPasswordResultDto`) to prevent enumeration; publishes `CustomerPasswordResetRequestedNotification` when member exists |
| `POST` | `/validate-reset-token` | **10 / 1 min / IP** (`429`) | `{ "email", "token" }` → verifies Umbraco Identity reset token → `{ "isValid", "email", "errorMessage" }` |
| `POST` | `/reset-password` | **10 / 1 min / IP** (`429`) | `{ "email", "token", "newPassword" }` → re-validates password rules and resets password → `ResetPasswordResultDto` |

## Password Reset View & Security Details

- **Logical `"Checkout/ResetPassword"` view resolution:** `GET /checkout/reset-password?email=...&token=...` (`CheckoutPasswordResetController`) validates the token on page load and renders logical view `"Checkout/ResetPassword"` with `PasswordResetViewModel` (`Email`, `Token`, `TokenValid`, `ErrorMessage`). Because Merchello searches host views before RCL views, ASP.NET Core checks **`~/Views/Checkout/ResetPassword.cshtml` first**, then legacy `~/App_Plugins/Merchello/Views/Checkout/ResetPassword.cshtml`, before falling back to the embedded RCL view. When `Merchello:EnableCheckout` is `false` (headless/SPA mode), `/checkout/reset-password` returns `404 Not Found` so your SPA handles the reset link using `POST /validate-reset-token` and `POST /reset-password`.
- **`resetBaseUrl` protection:** Defaults to `{MerchelloSettings.Store.WebsiteUrl}/checkout/reset-password`. Custom `resetBaseUrl` values must be absolute HTTP/HTTPS URLs matching `Store.WebsiteUrl`'s scheme, host, and port — otherwise Merchello falls back to the default URL to prevent token leakage.
- **Canonical email enforcement:** `MerchelloCheckoutController` sets `CheckoutViewModel.IsLoggedIn` and `MemberEmail` and clears stale basket emails, while `CheckoutApiController` enforces the signed-in member's canonical email on address and capture endpoints.
- **Brute-force & enumeration defense:** `POST /sign-in` enforces dual IP (`30/5m`) and IP+email (`10/5m`) rate limits returning `429 Too Many Requests` on top of Umbraco Identity lockout. `POST /validate-reset-token` and `POST /reset-password` each enforce **10 req/min per IP** (`429`). `POST /forgot-password` is limited to **5 req/15 min per IP** while still returning `200 OK` so attackers cannot probe account existence. See [Rate Limiting](../advanced/rate-limiting.md).

## `ICheckoutMemberService`

| Method | Purpose |
|--------|---------|
| `CheckEmailAsync(email, ct)` | Service-level member existence check (HTTP endpoint always returns `false`) |
| `ValidatePasswordAsync(password, ct)` | Validates against Umbraco Identity password policy |
| `SignInAsync(email, password, ct)` | Password sign-in with lockout and session failed-attempt tracking |
| `CreateMemberAsync(parameters, ct)` | Creates (or password-verifies) member, assigns `DefaultMemberGroup`, signs in |
| `GetOrEnsureMemberGroupAsync(ct)` / `GetMemberKeyByEmailAsync(email, ct)` | Group management and email lookup |
| `InitiatePasswordResetAsync(email, resetBaseUrl?, ct)` | Generates reset token and publishes `CustomerPasswordResetRequestedNotification` |
| `ValidateResetTokenAsync(email, token, ct)` / `ResetPasswordAsync(parameters, ct)` | Verifies token and updates password |
| `SignOutAsync(ct)` | Signs out current member |

## Next Steps

- [Checkout Flow Overview](./checkout-flow.md) — guest vs. member checkout lifecycle
- [Customizing Views](./checkout-razor.md) — overriding `~/Views/Checkout/ResetPassword.cshtml` and other checkout views
- [Digital Products](../products/digital-products.md) — why digital orders require member accounts
- [Rate Limiting](../advanced/rate-limiting.md) — all built-in `IRateLimiter` windows
