---
description: Customize Merchello's built-in checkout step by step, from no-code branding and analytics hooks to named Razor slots, confirmation redirects, and full view overrides.
---

# Customizing Checkout Views

Merchello's checkout views live inside its Razor Class Library (`~/App_Plugins/Merchello/Views/Checkout/`) and resolve by logical view name (`"Checkout/..."`). Start at the lowest customization level that meets your needs. You get automatic markup and security updates on every built-in view you leave untouched.

## The 4-Level Customization Ladder

### Level 1: Branding, Colors, Fonts & Policies (No Code)

Most stores never need to touch a `.cshtml` file. Configure your store logo, header banner, brand colors, font families, phone requirement, policies/legal URLs, and order-terms checkbox directly in the Umbraco backoffice under **Merchello → Settings** (**Store**, **Checkout**, and **Policies** tabs):

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root (Checkout tab)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Backoffice Checkout Branding Settings](../assets/screenshots/backoffice-checkout-settings.png){ loading=lazy }

<figcaption><strong>No-Code Checkout Branding:</strong> Configure header background image/color, logo position and width, brand colors, fonts, and policy consent checkboxes directly in Umbraco.</figcaption>
</figure>

- **Store tab:** Store name, logo, support email, phone, and website URL.
- **Policies tab:** Terms & Conditions / Privacy Policy rich-text content and optional external URLs (`TermsUrl`, `PrivacyUrl`).
- **Checkout tab:** Header banner/color, logo alignment/width, primary/accent/background/text/error colors, heading/body fonts, `BillingPhoneRequired`, custom script URL, confirmation redirect URL, and **Order Terms** checkbox (`ShowCheckbox` and `CheckboxRequired`, both `false` by default).

`{terms:...}` and `{privacy:...}` open side-pane modals backed by your backoffice policy content (any other `{key:Label}` token renders `~/Views/Checkout/{Key}.cshtml` if present). See [Store Settings & Modes](../store-configuration/store-settings.md) and [Configuration Reference](../getting-started/configuration-reference.md).

---

### Level 2: Custom Analytics & Tracking Scripts

To wire up GA4, GTM, Meta Pixel, Plausible, or custom tracking without editing `_Layout.cshtml`, set **Custom Script URL** in **Merchello → Settings → Checkout** (for example, `/js/checkout-analytics.js` hosted in your site's `wwwroot`). Merchello injects the script into the checkout layout automatically without overriding any Razor views.

Merchello loads your script automatically after `/App_Plugins/Merchello/js/checkout/analytics.js` and exposes `window.MerchelloCheckout.on(eventName, callback)`:

```javascript
// wwwroot/js/checkout-analytics.js
window.MerchelloCheckout.on('checkout:purchase', (data) => {
    window.dataLayer = window.dataLayer || [];
    window.dataLayer.push({
        event: 'purchase',
        ecommerce: {
            transaction_id: data.transaction_id,
            currency: data.currency,
            value: data.value,
            items: data.items.map(window.MerchelloCheckout.mapToGA4Item)
        }
    });
});
```

Available events: `checkout:begin`, `checkout:add_contact_info`, `checkout:add_shipping_info`, `checkout:add_payment_info`, `checkout:purchase`, and `checkout:error` (plus `onAny`, `off`, `mapToGA4Item`, `mapToMetaContents`, `getContentIds`, and `getTotalQuantity`).

---

### Level 3: Inject Custom Markup via Named Slots

Need a trust badge below the order summary, a delivery notice under shipping, or a custom promo banner above contact info, **without** rebuilding the checkout UI? Override `~/Views/Checkout/SinglePage.cshtml`, keep the `<merchello-checkout>` element intact, and place child elements with `data-checkout-slot`:

```text
┌─────────────────────────────────────┬───────────────────────────────┐
│  Express Checkout Buttons           │  Order Summary                │
│  [slot: before-contact]             │  (items, promo code, totals)  │
│  Contact & Account                  │  [slot: summary-footer]       │
│  Delivery Address                   │                               │
│  [slot: after-delivery]             │                               │
│  Shipping Method                    │                               │
│  [slot: after-shipping]             │                               │
│  Payment, Billing, Bumps & Terms    │                               │
│  [slot: after-payment]              │                               │
└─────────────────────────────────────┴───────────────────────────────┘
```

Copy the built-in [SinglePage.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/App_Plugins/Merchello/Views/Checkout/SinglePage.cshtml) to `~/Views/Checkout/SinglePage.cshtml` (keeping its `#checkout-initial-data` JSON `<script>` block untouched) and add your slots inside `<merchello-checkout>`:

```html
@* ~/Views/Checkout/SinglePage.cshtml (keep the @model + #checkout-initial-data script block above) *@
<script id="checkout-initial-data" type="application/json">@Html.Raw(JsonSerializer.Serialize(initialPayload, jsonOptions))</script>

<merchello-checkout data-script-id="checkout-initial-data">
    <div data-checkout-slot="before-contact" class="mb-4 rounded-lg bg-blue-50 p-3 text-sm text-blue-900">
        Free returns within 30 days on all orders.
    </div>

    <div data-checkout-slot="after-shipping" class="mt-3 text-xs text-gray-600">
        Orders placed before 2pm ship the same business day.
    </div>

    <div data-checkout-slot="summary-footer" class="mt-4 border-t border-gray-200 pt-4 text-xs text-gray-500">
        Need help? Call @Model.Store.Phone or email @Model.Store.Email.
    </div>
</merchello-checkout>
```

`<merchello-checkout>` captures all `data-checkout-slot` children on boot and renders them into their Light-DOM positions automatically.

---

### Level 4: Custom Confirmation Redirect or Full View Overrides

#### Redirecting to Your Own Thank-You Page

If you only want a custom order confirmation page inside Umbraco, set **Confirmation Redirect URL** in **Merchello → Settings → Checkout** (for example, `"/thank-you"`). After verifying `ConfirmationToken` and clearing the basket cookie, Merchello redirects to:

```text
/thank-you?invoiceId={guid}&invoiceNumber={number}
```

#### Overriding Individual Views in `~/Views/Checkout/`

Merchello registers `/Views/{0}.cshtml` **ahead of** `/App_Plugins/Merchello/Views/{0}.cshtml`, so ASP.NET Core checks your project first and falls back to the embedded RCL views for every file you don't override:

1. `YourProject/Views/Checkout/{ViewName}.cshtml` **(Recommended)**
2. `YourProject/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml` *(legacy override location, still supported)*
3. Merchello RCL embedded view (`~/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml`)

```text
YourProject/Views/Checkout/
  _Layout.cshtml         ← overrides checkout layout (never collides with /Views/Shared/_Layout.cshtml)
  SinglePage.cshtml      ← adds data-checkout-slot markup or custom layout
  _OrderSummary.cshtml   ← overrides confirmation order summary partial
  Confirmation.cshtml    ← overrides order confirmation page
```

!!! warning "Preserve `--color-*-rgb` CSS variables when overriding `_Layout.cshtml`"
    Merchello's compiled `checkout.css` uses Tailwind opacity utilities backed by space-separated RGB triplet variables: `--color-primary-rgb`, `--color-accent-rgb`, and `--color-error-rgb` (generated via `CheckoutCssHelper.ToRgbTriplet(...)`, e.g., `0 102 255`). If you override `_Layout.cshtml` and omit these three variables alongside `--color-primary`, `--color-accent`, and `--color-error`, button hovers, focus rings, and alert backgrounds will lose their color styling.

!!! warning "Display & Multi-Currency Invariant"
    In custom Razor views, render pre-calculated `Display*` and `TaxInclusive*` properties on `CheckoutViewModel` directly, never calculate totals, tax, or currency conversion in Razor or JS. See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Security Protections Built Into Checkout Views

- **Abandoned cart recovery:** `/checkout/recover/{token}` is handled automatically by `MerchelloCheckoutController` (validates token, restores basket, sets guest cookie, redirects to `/checkout/information`).
- **Confirmation & post-purchase protection:** Confirmation and post-purchase views verify the Data Protection-signed, time-bound `Merchello.ConfirmationToken` cookie (`ct1:...`) bound to `invoiceId`, return `Cache-Control: no-store, no-cache, must-revalidate, max-age=0`, and clear `MerchBasketId` + `merchello:Basket` automatically.

??? info "Reference: Built-In RCL Views & `CheckoutViewModel`"
    ### Built-In Views (`~/App_Plugins/Merchello/Views/Checkout/`)

    | View | Route / Step | Model |
    |------|--------------|-------|
    | `SinglePage.cshtml` | `Information`, `Shipping`, `Payment` | `CheckoutViewModel` |
    | `Confirmation.cshtml` | `/checkout/confirmation/{invoiceId}` | `CheckoutViewModel` |
    | `PostPurchase.cshtml` | `/checkout/post-purchase/{invoiceId}` | `CheckoutViewModel` |
    | `Return.cshtml` / `Cancel.cshtml` | `/checkout/return`, `/checkout/cancel` | `CheckoutViewModel` |
    | `ResetPassword.cshtml` | `/checkout/reset-password` (`CheckoutPasswordResetController`) | `PasswordResetViewModel` |
    | `_Layout.cshtml`, `_OrderSummary.cshtml` | Shared checkout layout and confirmation order summary partial | `CheckoutViewModel` |
    | `Terms.cshtml`, `Privacy.cshtml` | Reference templates (`terms`/`privacy` use DB-backed policies; custom `{key}` modals check `~/Views/Checkout/{Key}.cshtml` first) | None |

    ### `CheckoutViewModel` Properties

    | Group | Properties |
    |-------|------------|
    | **Core** | `Step`, `Settings` (`CheckoutSettings`), `Store` (`StoreSettings`), `Basket?`, `Session?` |
    | **Hydration & Mode** | `InitialState` (`CheckoutStateDto?`), `IsSimpleMode`, `IsDigitalOnly`, `IsSinglePageCheckout` |
    | **Location & Shipping** | `BillingCountries`, `ShippingCountries`, `ShippingGroups`, `DefaultCountryCode`, `DefaultStateCode` |
    | **Display Currency** | `DisplayCurrencyCode`, `DisplayCurrencySymbol`, `ExchangeRate`, `CurrencyDecimalPlaces`, `DisplayTotal`, `DisplaySubTotal`, `DisplayShipping`, `DisplayTax`, `DisplayDiscount` |
    | **Tax-Inclusive** | `DisplayPricesIncTax`, `TaxInclusiveDisplaySubTotal`, `FormattedTaxInclusiveDisplaySubTotal`, `TaxInclusiveDisplayDiscount`, `TaxIncludedMessage` |
    | **UI & Auth** | `HasItems`, `ShowDiscountCode`, `IsLoggedIn`, `MemberEmail`, `HasDigitalProducts`, `LogoPositionClass` |
    | **Confirmation & SDKs** | `Confirmation` (`OrderConfirmationDto?`), `ConfirmationUpsells` (`List<UpsellSuggestionDto>`), `LineItemsJson`, `AddressLookup` (`AddressLookupClientConfigDto?`), `ExpressCheckoutConfig` (`ExpressCheckoutConfigDto?`) |

## Next Steps

- [Checkout Flow Overview](./checkout-flow.md): lifecycle, routing, and payment integration types
- [Express Checkout](./express-checkout.md): configure one-tap digital wallets
- [Store Settings & Modes](../store-configuration/store-settings.md): backoffice store, checkout branding, policy, email, and UCP settings
- [Configuration Reference](../getting-started/configuration-reference.md): infrastructure `appsettings.json` settings (`EnableCheckout`, session timeouts, cookies, secrets)
- [Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md): how `checkout-app.js`, `checkout.css`, and payment adapters are built
