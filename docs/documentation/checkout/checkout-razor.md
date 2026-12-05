# Customizing Checkout Views

Checkout views ship inside the Merchello RCL under `~/App_Plugins/Merchello/Views/Checkout/`. Most stores only need branding configuration (`StoreSettings` + `CheckoutSettings`) or `ConfirmationRedirectUrl` — override views only for custom markup.

## Rendering & Views

[`CheckoutContentFinder`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/CheckoutContentFinder.cs) intercepts `/checkout/*` (after Umbraco's `ContentFinderByUrl`) into a virtual `MerchelloCheckoutPage` (`"MerchelloCheckout"`), which route-hijacks to [`MerchelloCheckoutController.Index`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/MerchelloCheckoutController.cs). No Umbraco content nodes are needed.

| View (`~/App_Plugins/Merchello/Views/Checkout/`) | Route / Step | Model |
|--------------------------------------------------|--------------|-------|
| `SinglePage.cshtml` | `Information`, `Shipping`, `Payment` | `CheckoutViewModel` |
| `Confirmation.cshtml` | `/checkout/confirmation/{invoiceId}` | `CheckoutViewModel` |
| `PostPurchase.cshtml` | `/checkout/post-purchase/{invoiceId}` | `CheckoutViewModel` |
| `Return.cshtml` / `Cancel.cshtml` | `/checkout/return`, `/checkout/cancel` | `CheckoutViewModel` |
| `ResetPassword.cshtml` | `/checkout/reset-password` (`CheckoutPasswordResetController`) | `PasswordResetViewModel` |
| `_Layout.cshtml`, `_AddressForm.cshtml`, `_ExpressCheckout.cshtml`, `_OrderSummary.cshtml` | Shared layout & partials | `CheckoutViewModel` |
| `Terms.cshtml`, `Privacy.cshtml` | Fallback for `GET /api/merchello/checkout/terms/{key}` | None |

## CheckoutViewModel

| Group | Properties |
|-------|------------|
| **Core** | `Step`, `Settings` (`CheckoutSettings`), `Store` (`StoreSettings`), `Basket?`, `Session?` |
| **Location & Shipping** | `BillingCountries`, `ShippingCountries`, `ShippingGroups`, `DefaultCountryCode`, `DefaultStateCode` |
| **Display Currency** | `DisplayCurrencyCode`, `DisplayCurrencySymbol`, `ExchangeRate`, `CurrencyDecimalPlaces`, `DisplayTotal`, `DisplaySubTotal`, `DisplayShipping`, `DisplayTax`, `DisplayDiscount` |
| **Tax-Inclusive** | `DisplayPricesIncTax`, `TaxInclusiveDisplaySubTotal`, `FormattedTaxInclusiveDisplaySubTotal`, `TaxInclusiveDisplayDiscount`, `TaxIncludedMessage` |
| **UI & Auth** | `HasItems`, `IsSinglePageCheckout`, `ShowDiscountCode`, `IsLoggedIn`, `MemberEmail`, `HasDigitalProducts`, `LogoPositionClass` |
| **Confirmation & SDKs** | `Confirmation` (`OrderConfirmationDto?`), `LineItemsJson`, `AddressLookup` (`AddressLookupClientConfigDto?`), `ExpressCheckoutConfig` (`ExpressCheckoutConfigDto?`) |

!!! warning "Display & Multi-Currency Invariant"
    Render pre-calculated `Display*` / `TaxInclusive*` properties directly — never compute totals, tax, or currency conversion in Razor or JS. Display multiplies (`amount * rate`); invoicing divides by the locked rate ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

## Overriding Views

### Option 1: Host Project Override

Because `MerchelloCheckoutController` and `CheckoutPasswordResetController` return explicit app-relative paths (`View("~/App_Plugins/Merchello/Views/Checkout/SinglePage.cshtml", ...)`), place overrides at the **same `App_Plugins` path** in your web project so ASP.NET Core resolves them ahead of the RCL:

```text
YourProject/App_Plugins/Merchello/Views/Checkout/
  SinglePage.cshtml      <-- overrides RCL view
  Confirmation.cshtml    <-- overrides RCL view
```

Overridden views do not receive future Merchello markup or Alpine.js updates automatically — keep overrides minimal.

### Option 2: Custom Confirmation Redirect

Set `Merchello:Checkout:ConfirmationRedirectUrl` (e.g., `"/thank-you"`). After validating `ConfirmationToken` and clearing the basket cookie, Merchello redirects to `/thank-you?invoiceId={guid}&invoiceNumber={number}`.

## Branding & Configuration

Bound from `appsettings.json` (`Merchello:Store` → [`StoreSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/StoreSettings.cs), `Merchello:Checkout` → [`CheckoutSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/CheckoutSettings.cs)) and overridable at runtime via DB-backed backoffice store settings (`IMerchelloStoreSettingsService`):

| Setting | Section | Default / Behaviour |
|---------|---------|---------------------|
| `Name`, `LogoUrl`, `Email`, `Phone`, `TermsUrl`, `PrivacyUrl` | `Store` | Header logo/title and footer contact/policy links |
| `HeaderBackgroundImageUrl`, `HeaderBackgroundColor` | `Checkout` | `null` — banner styling on `.checkout-header` |
| `LogoPosition`, `LogoMaxWidth` | `Checkout` | `Left` (`Left`/`Center`/`Right`), `200` px |
| `PrimaryColor`, `AccentColor`, `ErrorColor` | `Checkout` | `#000000`, `#0066FF`, `#DC2626` → CSS vars `--color-primary`, `--color-accent`, `--color-error` |
| `HeadingFontFamily`, `BodyFontFamily` | `Checkout` | `system-ui` → CSS vars `--font-heading`, `--font-body` |
| `BackgroundColor`, `TextColor` | `Checkout` | `#FFFFFF`, `#333333` → applied directly on `body` |
| `BillingPhoneRequired` (alias `RequirePhone`) | `Checkout` | `true` — requires billing phone number |
| `OrderTerms` | `Checkout` | Optional `{ ShowCheckbox, CheckboxText, CheckboxRequired }` supporting `{key:Label}` modal links |
| `ConfirmationRedirectUrl` | `Checkout` | `null` — custom post-payment redirect URL |
| `SessionSlidingTimeoutMinutes`, `SessionAbsoluteTimeoutMinutes`, `LogSessionExpirations` | `Checkout` | `30`, `240`, `true` ([Checkout Session](checkout-session.md)) |
| `CustomScriptUrl` | `Checkout` | `null` — script loaded in `_Layout.cshtml`; subscribe via `window.MerchelloCheckout.on('event', cb)` (e.g., `checkout:begin`) |

```json
{
  "Merchello": {
    "Store": { "Name": "My Store", "LogoUrl": "/img/logo.png" },
    "Checkout": {
      "PrimaryColor": "#111827",
      "AccentColor": "#2563EB",
      "OrderTerms": { "ShowCheckbox": true, "CheckboxText": "I agree to {terms:Terms} and {privacy:Privacy}", "CheckboxRequired": true },
      "CustomScriptUrl": "/js/checkout-analytics.js"
    }
  }
}
```

## Recovery Links & Security

- **Recovery links:** `/checkout/recover/{token}` is handled automatically by `MerchelloCheckoutController` (validates token, restores basket, sets guest cookie, redirects to `/checkout/information`).
- **Controller protections:** Confirmation and post-purchase views validate the `ConfirmationToken` cookie against `invoiceId`, emit `Cache-Control: no-store, no-cache, must-revalidate, max-age=0`, and clear `BasketId` + `merchello:Basket` cache automatically on valid confirmation.
