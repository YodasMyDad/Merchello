# Customizing Checkout Views

Checkout views ship inside the Merchello RCL under `~/App_Plugins/Merchello/Views/Checkout/` and are resolved via logical view names (`"Checkout/..."`) so host overrides in `~/Views/Checkout/` take priority automatically. Most stores only need branding configuration (`StoreSettings` + `CheckoutSettings`) or `ConfirmationRedirectUrl` — override views only for custom markup.

## Rendering & Views

[`CheckoutContentFinder`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/CheckoutContentFinder.cs) intercepts `/checkout/*` (after Umbraco's `ContentFinderByUrl`) into a virtual `MerchelloCheckoutPage` (`"MerchelloCheckout"`), which route-hijacks to [`MerchelloCheckoutController.Index`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/MerchelloCheckoutController.cs). No Umbraco content nodes are needed.

| View (`~/App_Plugins/Merchello/Views/Checkout/`) | Route / Step | Model |
|--------------------------------------------------|--------------|-------|
| `SinglePage.cshtml` | `Information`, `Shipping`, `Payment` | `CheckoutViewModel` |
| `Confirmation.cshtml` | `/checkout/confirmation/{invoiceId}` | `CheckoutViewModel` |
| `PostPurchase.cshtml` | `/checkout/post-purchase/{invoiceId}` | `CheckoutViewModel` |
| `Return.cshtml` / `Cancel.cshtml` | `/checkout/return`, `/checkout/cancel` | `CheckoutViewModel` |
| `ResetPassword.cshtml` | `/checkout/reset-password` (`CheckoutPasswordResetController`) | `PasswordResetViewModel` |
| `_Layout.cshtml`, `_OrderSummary.cshtml` | Shared checkout layout and confirmation order summary partial | `CheckoutViewModel` |
| `Terms.cshtml`, `Privacy.cshtml` | Reference templates (`terms` / `privacy` use DB-backed store policies; custom `{key}` modals resolve `~/Views/Checkout/{Key}.cshtml` first) | None |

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

`MerchelloCheckoutController`, `CheckoutPasswordResetController`, `CheckoutApiController.GetTermsContent` (custom-key fallback), and all built-in checkout layouts/partials use logical view names (`"Checkout/SinglePage"`, `"Checkout/_Layout"`, `"Checkout/_OrderSummary"`, etc.). Merchello registers `/Views/{0}.cshtml` **before** `/App_Plugins/Merchello/Views/{0}.cshtml`, so ASP.NET Core checks your host project first and falls back automatically to the RCL views:

1. `YourProject/Views/Checkout/{ViewName}.cshtml` **(Recommended)**
2. `YourProject/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml` *(legacy override location, still supported)*
3. Merchello RCL embedded view (`~/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml`)

```text
YourProject/Views/Checkout/
  _Layout.cshtml         <-- overrides checkout layout without colliding with /Views/Shared/_Layout.cshtml
  SinglePage.cshtml      <-- overrides single-page checkout view (or injects data-checkout-slot content)
  _OrderSummary.cshtml   <-- overrides confirmation order summary partial
  Confirmation.cshtml    <-- overrides confirmation view
```

You can override a single view, layout, or partial in `~/Views/Checkout/` while inheriting the remaining RCL views untouched. Overridden views do not receive future Merchello markup updates automatically — keep overrides minimal.

### Slot Injection in `SinglePage.cshtml`

When overriding `~/Views/Checkout/SinglePage.cshtml`, you can keep `<merchello-checkout>` intact and inject custom Razor markup into named slots via `data-checkout-slot`:

```html
<merchello-checkout data-script-id="checkout-initial-data">
    <div data-checkout-slot="before-contact">...</div>
    <div data-checkout-slot="after-delivery">...</div>
    <div data-checkout-slot="after-shipping">...</div>
    <div data-checkout-slot="after-payment">...</div>
    <div data-checkout-slot="summary-footer">...</div>
</merchello-checkout>
```

### Option 2: Custom Confirmation Redirect

Set `Merchello:Checkout:ConfirmationRedirectUrl` (e.g., `"/thank-you"`). After validating `ConfirmationToken` and clearing the basket cookie, Merchello redirects to `/thank-you?invoiceId={guid}&invoiceNumber={number}`.

## Branding & Configuration

Bound from `appsettings.json` (`Merchello:Store` → [`StoreSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/StoreSettings.cs), `Merchello:Checkout` → [`CheckoutSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/CheckoutSettings.cs)) and overridable at runtime via DB-backed backoffice store settings (`IMerchelloStoreSettingsService`):

| Setting | Section | Default / Behaviour |
|---------|---------|---------------------|
| `Name`, `LogoUrl`, `Email`, `Phone`, `TermsUrl`, `PrivacyUrl` | `Store` | Header logo/title and footer contact/policy links |
| `HeaderBackgroundImageUrl`, `HeaderBackgroundColor` | `Checkout` | `null` — banner styling on `.checkout-header` |
| `LogoPosition`, `LogoMaxWidth` | `Checkout` | `Left` (`Left`/`Center`/`Right`), `200` px |
| `PrimaryColor`, `AccentColor`, `ErrorColor` | `Checkout` | `#000000`, `#0066FF`, `#DC2626` → CSS vars `--color-primary`, `--color-accent`, `--color-error` **and** RGB triplets `--color-primary-rgb`, `--color-accent-rgb`, `--color-error-rgb` (used by Tailwind opacity utilities) |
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
- **Controller protections:** Confirmation and post-purchase views validate a Data Protection-signed, time-bound `ConfirmationToken` cookie (`ct1:...`) bound to `invoiceId`, emit `Cache-Control: no-store, no-cache, must-revalidate, max-age=0`, and clear `BasketId` + `merchello:Basket` cache automatically on valid confirmation.
