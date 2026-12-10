---
description: Customize Merchello's built-in checkout step by step, from no-code branding and analytics hooks to named Razor slots, confirmation redirects, and full view overrides.
---

# Customizing Checkout Views

Merchello's checkout views live in its Razor Class Library (`~/App_Plugins/Merchello/Views/Checkout/`) and resolve by logical view name (`"Checkout/..."`). Start at the lowest customization level that meets your needs so untouched built-in views receive automatic markup and security updates.

## 4-Level Customization Ladder

### Level 1: Branding, Colors, Fonts & Policies (No Code)

Configure store branding, colors, fonts, legal policies, and consent checkboxes in **Merchello → Store Settings** (**Store**, **Checkout**, and **Policies** tabs; in multi-store setups, click **Customize Checkout** directly from **Merchello → Stores**):

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root (Checkout tab)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Backoffice Checkout Branding Settings](../assets/screenshots/backoffice-checkout-settings.png){ loading=lazy }

<figcaption><strong>No-Code Checkout Branding:</strong> Configure header background image/color, logo position and width, brand colors, fonts, and policy consent checkboxes directly in Umbraco.</figcaption>
</figure>

- **Store tab:** Store name, logo, support email, phone, and website URL (all scoped per store in multi-store setups).
- **Policies tab:** Terms & Conditions / Privacy Policy rich-text content and optional external URLs (`TermsUrl`, `PrivacyUrl`).
- **Checkout tab:** Header banner/color, logo alignment/width, primary/accent/background/text/error colors, heading/body fonts, `BillingPhoneRequired`, custom script URL, confirmation redirect URL, **Order Terms** checkbox (`ShowCheckbox` and `CheckboxRequired`, both `false` by default), and a **Live Checkout Preview**. In multi-store setups, every branding, policy, script, and redirect setting applies independently per store.

`{terms:...}` and `{privacy:...}` open side-pane modals backed by backoffice policy content (any other `{key:Label}` token renders `~/Views/Checkout/{Key}.cshtml` if present). See [Store Settings & Modes](../store-configuration/store-settings.md) and [Configuration Reference](../getting-started/configuration-reference.md).

### Level 2: Custom Analytics & Tracking Scripts

Set **Custom Script URL** in **Merchello → Store Settings → Checkout** (e.g. `/js/checkout-analytics.js` in `wwwroot`) to wire up GA4, GTM, Meta Pixel, or Plausible without editing `_Layout.cshtml`. Merchello loads your script after `/App_Plugins/Merchello/js/checkout/analytics.js` and exposes `window.MerchelloCheckout.on(eventName, callback)`:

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

Events: `checkout:begin`, `checkout:add_contact_info`, `checkout:add_shipping_info`, `checkout:add_payment_info`, `checkout:purchase`, `checkout:error` (helpers: `onAny`, `off`, `mapToGA4Item`, `mapToMetaContents`, `getContentIds`, `getTotalQuantity`).

### Level 3: Inject Custom Markup via Named Slots

To add trust badges, notices, or promo banners without rebuilding the checkout UI, copy [SinglePage.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/App_Plugins/Merchello/Views/Checkout/SinglePage.cshtml) to `~/Views/Checkout/SinglePage.cshtml` (keeping `#checkout-initial-data` and `<merchello-checkout>` intact) and add `data-checkout-slot` children:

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

```html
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

`<merchello-checkout>` captures all `data-checkout-slot` children on boot and renders them into their Light-DOM positions.

### Level 4: Confirmation Redirect & Full View Overrides

- **Confirmation Redirect URL:** Set in **Merchello → Store Settings → Checkout** (e.g. `"/thank-you"`). After verifying `ConfirmationToken` and clearing the basket cookie, Merchello redirects to `/thank-you?invoiceId={guid}&invoiceNumber={number}`.
- **View search order (with Multi-Store overrides):** Merchello registers `/Views/{0}.cshtml` ahead of `/App_Plugins/Merchello/Views/{0}.cshtml`, and automatically probes a store-specific subfolder first using the active store's `storeKey` (e.g. `uk`, `eu`):
  1. `YourProject/Views/Checkout/{storeKey}/{ViewName}.cshtml` *(per-store override, including `_Layout.cshtml`)*
  2. `YourProject/Views/Checkout/{ViewName}.cshtml` *(shared override across all stores — recommended)*
  3. `YourProject/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml` *(legacy override)*
  4. Embedded RCL view (`~/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml`)
  Overriding `_Layout.cshtml`, `SinglePage.cshtml`, `_OrderSummary.cshtml`, or `Confirmation.cshtml` never collides with `/Views/Shared/_Layout.cshtml`. The built-in `_Layout.cshtml` also emits `data-store-key="{storeKey}"` on `<body>` for simple per-store CSS overrides.

!!! warning "Preserve `--color-*-rgb` and `--checkout-*` CSS variables when overriding `_Layout.cshtml`"
    Merchello's `checkout.css` uses Tailwind opacity utilities backed by space-separated RGB triplets (`--color-primary-rgb`, `--color-accent-rgb`, `--color-error-rgb`, generated via `CheckoutCssHelper.ToRgbTriplet(...)`, e.g. `0 102 255`) plus semantic theme tokens (`--checkout-bg`, `--checkout-surface`, `--checkout-surface-subtle`, `--checkout-text`, `--checkout-text-muted`, `--checkout-border`). Stripe Elements adapters also read these custom properties so embedded payment iframes match custom themes automatically. Omitting them breaks button hovers, focus rings, alert backgrounds, and custom/dark theme contrast.

!!! warning "Display & Multi-Currency Invariant"
    Render pre-calculated `Display*` and `TaxInclusive*` properties on `CheckoutViewModel` directly; never calculate totals, tax, or FX in Razor or JS ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

## Built-In View Security

- **Abandoned cart recovery:** `/checkout/recover/{token}` validates the token, restores the basket, sets the guest cookie, and redirects to `/checkout/information`.
- **Confirmation & post-purchase protection:** Verifies the Data Protection-signed, time-bound `Merchello.ConfirmationToken` cookie (`ct1:...`) bound to `invoiceId`, sends `Cache-Control: no-store, no-cache, must-revalidate, max-age=0`, and clears `MerchBasketId` + `merchello:Basket`.

??? info "Reference: Built-In RCL Views & `CheckoutViewModel`"
    ### Built-In Views (`~/App_Plugins/Merchello/Views/Checkout/`)

    | View | Route / Step | Model |
    |------|--------------|-------|
    | `SinglePage.cshtml` | `Information`, `Shipping`, `Payment` | `CheckoutViewModel` |
    | `Confirmation.cshtml` | `/checkout/confirmation/{invoiceId}` | `CheckoutViewModel` |
    | `PostPurchase.cshtml` | `/checkout/post-purchase/{invoiceId}` | `CheckoutViewModel` |
    | `Return.cshtml` / `Cancel.cshtml` | `/checkout/return`, `/checkout/cancel` | `CheckoutViewModel` |
    | `RecoveryStatus.cshtml` / `RecoveryUnsubscribe.cshtml` | `/checkout/recover/{token}` (error/expired status) &amp; `/checkout/recovery/unsubscribe` | Recovery status / unsubscribe view model |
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

- [Checkout Flow, Session & Authentication](./checkout-flow.md) · [Multi-Store Storefront, Routing & Checkout](../global-commerce/multi-store-storefront.md)
- [Express Checkout](./express-checkout.md)
- [Store Settings & Modes](../store-configuration/store-settings.md) & [Configuration Reference](../getting-started/configuration-reference.md)
- [Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md)
