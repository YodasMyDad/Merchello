---
description: Customize Merchello's built-in checkout step by step, from no-code branding and analytics hooks to named Razor slots, confirmation redirects, and full view overrides.
---

# Customizing Checkout Views

Merchello's checkout views live in its Razor Class Library (`~/App_Plugins/Merchello/Views/Checkout/`) and resolve by logical view name (`"Checkout/..."`). Start at the lowest customization level that meets your needs so untouched built-in views receive automatic markup and security updates.

## 4-Level Customization Ladder

### Level 1: Branding, Colors, Fonts & Policies (No Code)

Configure store branding, colors, fonts, legal policies, and consent checkboxes in **Merchello → Configuration → Store Settings** (**General & Policies** and **Checkout**; in multi-store setups, click **Customize Checkout** directly from **Merchello → Configuration → Stores**):

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-settings-checkout/edit/checkout/view/appearance</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Backoffice Checkout Branding Settings](../assets/screenshots/backoffice-checkout-settings.png){ loading=lazy }

<figcaption><strong>No-Code Checkout Branding:</strong> Configure header background image/color, logo position and width, brand colors, fonts, and inspect a live side-by-side preview under <strong>Store Settings → Checkout → Appearance</strong> (with checkout fields, consent terms, redirects, and recovery timings on <strong>Flow &amp; Recovery</strong>).</figcaption>
</figure>

- **General & Policies → Store & Currency:** Store name, logo, support email, phone, and website URL (all scoped per store in multi-store setups).
- **General & Policies → Policies & Legal:** DB-backed rich-text content and optional external URLs for **Terms & Conditions** (`TermsContent`, `TermsUrl`), **Privacy Policy** (`PrivacyContent`, `PrivacyUrl`), **Refund Policy** (`RefundPolicyContent`, `RefundPolicyUrl`, hosted at `/checkout/refund-policy`), and **Shipping Policy** (`ShippingPolicyContent`, `ShippingPolicyUrl`, hosted at `/checkout/shipping-policy`).
- **Checkout → Appearance:** Header banner/color, logo alignment/width, primary/accent/background/text/error colors, heading/body fonts, and a side-by-side **Live Checkout Preview**.
- **Checkout → Flow & Recovery:** Configurable checkout fields (`GuestCheckoutPolicy`, `BillingPhoneRequired`, `CompanyFieldMode`, `ShowAddressTwoField`, `ShowMarketingOptIn`, `DefaultMarketingOptIn`, `RequireMarketingDoubleOptIn`, `HideGiftCardInputWhenUnused`, `ShowOrderNotes`, `ShowDeliveryInstructions`, `ShowGiftOptions`), custom script URL, confirmation redirect URL, **Order Terms** checkbox (`ShowCheckbox` and `CheckboxRequired`, both `false` by default), and abandoned checkout recovery timings. In multi-store setups, every branding, policy, script, and redirect setting applies independently per store.

`{terms:...}`, `{privacy:...}`, `{refund:...}` / `{refundPolicy:...}`, and `{shipping:...}` / `{shippingPolicy:...}` open side-pane modals backed by backoffice DB policy content (falling back to `~/Views/Checkout/{Key}.cshtml` when unconfigured; any other `{key:Label}` token renders `~/Views/Checkout/{Key}.cshtml` if present). See [Store Settings & Modes](../store-configuration/store-settings.md) and [Configuration Reference](../getting-started/configuration-reference.md).

### Level 2: Custom Analytics & Tracking Scripts

Set **Custom Script URL** in **Merchello → Configuration → Store Settings → Checkout → Flow & Recovery** (e.g. `/js/checkout-analytics.js` in `wwwroot`) to wire up GA4, GTM, Meta Pixel, or Plausible without editing `_Layout.cshtml`. Merchello loads your script after `/App_Plugins/Merchello/js/checkout/analytics.js` and exposes `window.MerchelloCheckout.on(eventName, callback)`:

!!! warning "Custom Script URL Host Allowlist"
    For XSS and supply-chain protection, `_Layout.cshtml` only emits `<script src="...">` when `CustomScriptUrl` is a **root-relative path** (e.g. `/js/checkout-analytics.js`, rejecting `//` and `/\`) or an **`https://` URL on an allowlisted host** (the current request host, `Store.WebsiteUrl`'s host, or a hostname registered to the active store under **Merchello → Stores → Domains & Routing**). Arbitrary third-party CDN URLs (such as `https://www.googletagmanager.com/...`) are **silently suppressed**—host a small same-origin script at `/js/checkout-analytics.js` to bridge events to `dataLayer` or your tag manager.

!!! warning "Pages with a token in their address load no tracking"
    A basket reminder link, an unsubscribe link, a marketing confirmation link and the page after an external payment have a token in their address that still works. `_Layout.cshtml` loads neither `analytics.js` nor your custom script there (`Model.HasTokenInAddress`), because tracking tools store the full page address. If you have your own `_Layout.cshtml`, put the same condition around your scripts. The confirmation page still loads both.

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

`checkout:error` has `error_type`, `error_message` and `step` (`payment` or `checkout`). The types are `payment_failed`, `payment_refused` (nothing was charged, for example because the total changed), `payment_unconfirmed` (it is not known yet whether the shopper paid) and `checkout_failed`.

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

- **Confirmation Redirect URL:** Set in **Merchello → Configuration → Store Settings → Checkout → Flow & Recovery** (e.g. `"/thank-you"`). After verifying `ConfirmationToken` and clearing the basket cookie, Merchello redirects to `/thank-you?invoiceId={guid}&invoiceNumber={number}`.
- **View search order (with Multi-Store overrides):** Merchello registers `/Views/{0}.cshtml` ahead of `/App_Plugins/Merchello/Views/{0}.cshtml`, and automatically probes a store-specific subfolder first using the active store's `storeKey` (e.g. `uk`, `eu`):
  1. `YourProject/Views/Checkout/{storeKey}/{ViewName}.cshtml` *(per-store override, including `_Layout.cshtml`)*
  2. `YourProject/Views/Checkout/{ViewName}.cshtml` *(shared override across all stores — recommended)*
  3. `YourProject/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml` *(legacy override)*
  4. Embedded RCL view (`~/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml`)
  Overriding `_Layout.cshtml`, `SinglePage.cshtml`, `_OrderSummary.cshtml`, or `Confirmation.cshtml` never collides with `/Views/Shared/_Layout.cshtml`. The built-in `_Layout.cshtml` also emits `data-store-key="{storeKey}"` on `<body>` for simple per-store CSS overrides.

!!! warning "Preserve `--color-*-rgb`, `--checkout-*`, and `--font-*` CSS variables when overriding `_Layout.cshtml`"
    Merchello's `checkout.css` uses Tailwind opacity utilities backed by space-separated RGB triplets (`--color-primary-rgb`, `--color-accent-rgb`, `--color-error-rgb`, generated via `CheckoutCssHelper.ToRgbTriplet(...)`, e.g. `0 102 255`), `--color-primary-contrast` (auto-contrasting primary button text), semantic theme tokens (`--checkout-bg`, `--checkout-surface`, `--checkout-surface-subtle`, `--checkout-text`, `--checkout-text-muted`, `--checkout-border`, `--checkout-header-bg`, `--checkout-header-text`), and font stacks (`--font-heading`, `--font-body`). Stripe Elements adapters also read these custom properties so embedded payment iframes match custom themes automatically. Omitting them breaks button hovers, focus rings, alert backgrounds, and custom/dark theme contrast.

!!! warning "Display & Multi-Currency Invariant"
    Render pre-calculated `Display*` and `TaxInclusive*` properties on `CheckoutViewModel` directly; never calculate totals, tax, or FX in Razor or JS ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

## Built-In View Security

- **Abandoned cart recovery:** `/checkout/recover/{token}` validates the token and shows a button. The button posts back to the same URL with an antiforgery token, which restores the basket (with the items the visitor already had), sets the guest cookie, and redirects to `/checkout/information`. Do not submit that form by script: mail scanners would then stop your reminders.
- **Confirmation & post-purchase protection:** Verifies the Data Protection-signed, time-bound `Merchello.ConfirmationToken` cookie (`ct1:...`) bound to `invoiceId`, sends `Cache-Control: no-store, no-cache, must-revalidate, max-age=0`, and clears `MerchBasketId` + `merchello:Basket`.

??? info "Reference: Built-In RCL Views & `CheckoutViewModel`"
    ### Built-In Checkout Views (`~/App_Plugins/Merchello/Views/Checkout/`)

    | View | Route / Step | Model |
    |------|--------------|-------|
    | `SinglePage.cshtml` | `Information`, `Shipping`, `Payment` | `CheckoutViewModel` |
    | `Confirmation.cshtml` | `/checkout/confirmation/{invoiceId}` | `CheckoutViewModel` |
    | `PostPurchase.cshtml` | `/checkout/post-purchase/{invoiceId}` | `CheckoutViewModel` |
    | `Return.cshtml` / `Cancel.cshtml` | `/checkout/return`, `/checkout/cancel` | `CheckoutViewModel` |
    | `OrderLookup.cshtml` | `/checkout/order-lookup` | `OrderLookupViewModel` |
    | `OrderStatus.cshtml` | `/checkout/order-status/{token}` | `OrderStatusPageViewModel` |
    | `RecoveryContinue.cshtml` | `/checkout/recover/{token}` (valid link) | `CheckoutRecoveryStatusViewModel` |
    | `RecoveryStatus.cshtml` | `/checkout/recover/{token}` (error/expired status), and in a browser also a payment link (`/checkout/draft/{token}`) or download link (`/api/merchello/downloads/{token}`) that does not work. `SignInUrl` is set when the customer has to sign in | `CheckoutRecoveryStatusViewModel` |
    | `RecoveryUnsubscribe.cshtml` | `/checkout/recovery/unsubscribe` | `CheckoutRecoveryUnsubscribeViewModel` |
    | `ResetPassword.cshtml` | `/checkout/reset-password` | `PasswordResetViewModel` |
    | `ActivateAccount.cshtml` | `/account/activate` | `AccountActivationViewModel` |
    | `MarketingConsentConfirm.cshtml` | `/marketing/confirm` | `MarketingConsentConfirmViewModel` |
    | `PolicyPage.cshtml` | `/checkout/refund-policy`, `/checkout/shipping-policy` | `CheckoutPolicyPageViewModel` |
    | `Terms.cshtml`, `Privacy.cshtml`, `RefundPolicy.cshtml`, `ShippingPolicy.cshtml` | Default fallback templates when DB policy rich text is unconfigured (custom `{key}` modals check `~/Views/Checkout/{Key}.cshtml` first) | None |
    | `_Layout.cshtml`, `_OrderSummary.cshtml` | Shared checkout layout and confirmation order summary partial | `CheckoutViewModel` |

    ### Built-In Reviews & Waitlist Views (`~/App_Plugins/Merchello/Views/{Reviews,Waitlist}/`)

    | View | Route | Model |
    |------|-------|-------|
    | `Views/Reviews/Submit.cshtml` | `/reviews/submit/{token}` | `ReviewSubmissionViewModel` |
    | `Views/Reviews/Unsubscribe.cshtml` | `/reviews/unsubscribe` | `ReviewUnsubscribeViewModel` |
    | `Views/Waitlist/Unsubscribe.cshtml` | `/waitlist/unsubscribe` | `BackInStockUnsubscribeController.WaitlistUnsubscribeViewModel` |

    ### `CheckoutViewModel` Properties

    | Group | Properties |
    |-------|------------|
    | **Core** | `Step`, `Settings` (`CheckoutSettings`), `Store` (`StoreSettings`), `Basket?`, `Session?` |
    | **Hydration & Mode** | `InitialState` (`CheckoutStateDto?`), `IsSimpleMode`, `IsDigitalOnly`, `IsSinglePageCheckout` |
    | **Multi-Store & Localization** | `StoreKey`, `StoreHomeUrl`, `CheckoutBaseUrl`, `LayoutViewName`, `HasTokenInAddress`, `Culture`, `LocalizedStrings` |
    | **Location & Shipping** | `BillingCountries`, `ShippingCountries`, `ShippingGroups`, `DefaultCountryCode`, `DefaultStateCode` |
    | **Display Currency** | `DisplayCurrencyCode`, `DisplayCurrencySymbol`, `ExchangeRate`, `CurrencyDecimalPlaces`, `DisplayTotal`, `DisplaySubTotal`, `DisplayShipping`, `DisplayTax`, `DisplayDiscount` |
    | **Tax-Inclusive** | `DisplayPricesIncTax`, `TaxInclusiveDisplaySubTotal`, `FormattedTaxInclusiveDisplaySubTotal`, `TaxInclusiveDisplayDiscount`, `TaxIncludedMessage` |
    | **UI, Auth & Recovery** | `HasItems`, `ShowDiscountCode`, `IsLoggedIn`, `MemberEmail`, `HasDigitalProducts`, `LogoPositionClass`, `RecoveryNotice`, `RecoveryWarnings` |
    | **Confirmation & SDKs** | `Confirmation` (`OrderConfirmationDto?`), `ConfirmationUpsells` (`List<UpsellSuggestionDto>`), `LineItemsJson`, `AddressLookup` (`AddressLookupClientConfigDto?`), `ExpressCheckoutConfig` (`ExpressCheckoutConfigDto?`) |

## Next Steps

- [Checkout Flow, Session & Authentication](./checkout-flow.md) · [Multi-Store Storefront, Routing & Checkout](../global-commerce/multi-store-storefront.md)
- [Express Checkout](./express-checkout.md)
- [Store Settings & Modes](../store-configuration/store-settings.md) & [Configuration Reference](../getting-started/configuration-reference.md)
- [Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md)
