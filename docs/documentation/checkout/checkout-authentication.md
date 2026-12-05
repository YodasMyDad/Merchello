# Checkout Authentication

Wraps Umbraco's member system (`IMemberManager`, `IMemberSignInManager`) via `ICheckoutMemberService` to support guest checkout, member sign-in, inline sign-up, password validation, and password resets inside the checkout UI.

Source: [ICheckoutMemberService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutMemberService.cs) · [CheckoutMemberService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Services/CheckoutMemberService.cs) · [CheckoutApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) · [CheckoutPasswordResetController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPasswordResetController.cs)

## Customer States

- **Guest:** Email only; a `Customer` record is auto-created at order creation with no Umbraco member.
- **Sign in:** Authenticates an existing Umbraco member via `POST /sign-in`.
- **Sign up:** Including `password` on `POST /addresses` creates (or password-verifies) an Umbraco member and signs them in.

!!! warning "Digital products require an account"
    When a basket contains digital products, guest checkout is disabled (`CheckoutViewModel.HasDigitalProducts = true`). Enforced server-side via `ICheckoutService.BasketHasDigitalProductsAsync()` in both `InitializeCheckoutAsync` and `InitiatePaymentAsync`.

## API Endpoints (`/api/merchello/checkout`)

| Method | Endpoint | Request | Behaviour / Response |
|--------|----------|---------|----------------------|
| `POST` | `/check-email` | `{ "email" }` | Unconditionally returns `200 OK` `{ "hasExistingAccount": false }` (anti-enumeration; no DB lookup) |
| `POST` | `/validate-password` | `{ "password" }` | Validates against Umbraco Identity rules → `{ "isValid", "errors" }` |
| `POST` | `/sign-in` | `{ "email", "password" }` | Signs in with lockout (`lockoutOnFailure: true`), links `MemberKey` onto `Customer`, returns `SignInResultDto` (`failedAttempts`, `showForgotPassword` once `>= 3`) |
| `POST` | `/sign-out` | — | Signs out current member → `{ "success": true }` |
| `POST` | `/addresses` | `SaveAddressesRequestDto` with `password` | Ensures `DefaultMemberGroup`; if member exists, verifies password before linking/signing in; else creates member (`DefaultMemberTypeAlias`), signs in, and links `MemberKey` to `Customer` (failures log warning only) |
| `POST` | `/forgot-password` | `{ "email", "resetBaseUrl"? }` | Always returns `200 OK` (`ForgotPasswordResultDto`); if member exists, publishes `CustomerPasswordResetRequestedNotification` |
| `POST` | `/validate-reset-token` | `{ "email", "token" }` | Verifies Umbraco Identity password reset token → `{ "isValid", "email", "errorMessage" }` |
| `POST` | `/reset-password` | `{ "email", "token", "newPassword" }` | Re-validates password rules and resets password → `ResetPasswordResultDto` |

## Password Reset & Security

- **`resetBaseUrl` validation:** Defaults to `{MerchelloSettings.Store.WebsiteUrl}/checkout/reset-password`. Custom values must be absolute HTTP/HTTPS URLs matching `Store.WebsiteUrl`'s scheme, host, and port (otherwise falls back to default to prevent token leakage).
- **Reset page:** `GET /checkout/reset-password?email=...&token=...` (`CheckoutPasswordResetController`) validates the token and renders `~/App_Plugins/Merchello/Views/Checkout/ResetPassword.cshtml` with `PasswordResetViewModel` (`Email`, `Token`, `TokenValid`, `ErrorMessage`).
- **Logged-in detection:** `MerchelloCheckoutController` sets `CheckoutViewModel.IsLoggedIn` and `MemberEmail`, syncs stale basket emails, and `CheckoutApiController` enforces the signed-in member's canonical email on address/capture requests.
- **Rate limits:** `POST /forgot-password` is limited to **5 req / 15 min per IP** (`forgot-password:{ip}`), still returning `200 OK` when throttled to prevent enumeration. `POST /check-email` is not rate-limited (no DB hit). See [Rate Limiting](../advanced/rate-limiting.md).

## ICheckoutMemberService

| Method | Purpose |
|--------|---------|
| `CheckEmailAsync(email, ct)` | Service-level member existence check (HTTP endpoint always returns `false`) |
| `ValidatePasswordAsync(password, ct)` | Validates against Umbraco Identity password rules |
| `SignInAsync(email, password, ct)` | Password sign-in with lockout and session failed-attempt tracking |
| `CreateMemberAsync(parameters, ct)` | Creates (or password-verifies) member, assigns `DefaultMemberGroup`, signs in |
| `GetOrEnsureMemberGroupAsync(ct)` / `GetMemberKeyByEmailAsync(email, ct)` | Group management and email lookup |
| `InitiatePasswordResetAsync(email, resetBaseUrl?, ct)` | Generates reset token + publishes `CustomerPasswordResetRequestedNotification` |
| `ValidateResetTokenAsync(email, token, ct)` / `ResetPasswordAsync(parameters, ct)` | Verifies token and updates password |
| `SignOutAsync(ct)` | Signs out current member |
