---
title: Customer Account Portal
description: Drop-in Umbraco Member self-service Customer Account Portal (<merchello-account-portal>) and authenticated REST API (/api/merchello/account/*) for orders, reorders, subscriptions, addresses, gift cards, saved cards, and digital downloads.
---

# Customer Account Portal

<p class="merch-lead">
  Give signed-in Umbraco Members a complete self-service account portal—Orders &amp; 1-click Reorder, Returns / RMA, Subscriptions, Address Book CRUD, Profile, Gift Cards &amp; Store Credit, Digital Downloads, and Saved Payment Methods—with a single Razor ViewComponent or HTML tag.
</p>

!!! tip "Looking for all 30 Storefront Widgets?"
    `<merchello-account-portal>` is one of **13 self-hosted Web Components** and **17 customizable Razor Widgets** shipped with Merchello. For `<merchello-mini-cart>`, `<merchello-product-search>`, `<merchello-country-switcher>`, `<merchello-add-to-cart>`, `<merchello-product-grid>`, `<merchello-upsells>`, `<merchello-back-in-stock>`, `<merchello-product-reviews>`, `<merchello-star-rating>`, `<merchello-reviews-carousel>`, `<merchello-gift-card-balance>`, and SSR Razor widgets, see the **[Storefront Widgets Overview](../widgets/index.md)**.

## Architecture

```mermaid
flowchart LR
    AP["merchello-account-portal\n/App_Plugins/Merchello/js/storefront/account-portal.js"] --> AccountAPI["/api/merchello/account/*\n(Umbraco Member Auth + CSRF Guard)"]
    AccountAPI --> Guard["Customer Ownership &\nIsAnonymized == false Guard"]
    AccountAPI --> StoreCtx["IStoreContext\n(Store, Market, Currency, Culture)"]
    AP -.->|"Reorder emits merchello:cart-updated"| MiniCart["merchello-mini-cart / /checkout"]
```

## Included Portal Tabs (8)

Deep-link directly to any tab via `?tab=` (`orders`, `returns`, `subscriptions`, `addresses`, `profile`, `gift-cards`, `downloads`, `payment-methods`) — for example `/account?tab=returns`.

1. **Orders (`?tab=orders`):** Paginated order history ("Load more"), itemized receipts with full financial breakdown (subtotal, discount, shipping, payment fee, tax, total) and billing/shipping addresses, **PDF Invoice download**, tracking numbers, return initiation for eligible orders, and **1-click Reorder** (adds items back to the active basket and dispatches `merchello:cart-updated`).
2. **Returns / RMA (`?tab=returns`):** Paginated self-service return requests, eligibility checks per order line item, status timeline, return shipping address & instructions when approved, customer return tracking submission, return cancellation, and restocking fee / refund breakdown.
3. **Subscriptions (`?tab=subscriptions`):** View recurring plans across Stripe, PayPal, and Braintree; pause, resume, cancel, skip next delivery, update item quantity, update delivery shipping address, switch saved payment method, or launch the hosted provider billing portal.
4. **Addresses (`?tab=addresses`):** Create, edit, delete, and set default shipping/billing addresses with populated Country & Region/State dropdowns plus company, line 2, and phone fields, reused automatically in `/checkout`.
5. **Profile & Account Security (`?tab=profile`):** Update member contact details, manage marketing preferences (including resending marketing double opt-in confirmation emails when pending), and change password directly in-portal; sign out cleanly from the portal header (with optional `logout-redirect-url` and automatic safe `returnUrl` preservation on sign-in links).
6. **Gift Cards (`?tab=gift-cards`):** View customer-assigned gift cards and [cards sent to a confirmed address](../products/gift-cards.md#1-click-store-credit-at-checkout-account-portal), Available Store Credit summary banner (grouped by currency with Store Credit / Gift Card badges), balances, and expiration dates.
7. **Digital Downloads (`?tab=downloads`):** Re-download purchased digital products via signed HMAC tokens.
8. **Saved Payment Methods (`?tab=payment-methods`):** Add new cards/wallets (Stripe SetupIntent, Braintree Drop-in, PayPal Vault redirect, or custom providers), set default, and remove saved methods with inline confirmation (see [Saved Payment Methods](../payments/saved-payment-methods.md)).

## Drop-In Setup

=== "Umbraco Razor (Recommended)"

    Create an Umbraco `/account` page (with `<merchello-storefront-head />` in your layout) and invoke the Razor ViewComponent:

    ```razor
    @await Component.InvokeAsync("MerchelloAccountPortal", new
    {
        loginUrl = "/login",
        checkoutUrl = "/checkout"
    })
    ```

=== "Headless SPA / Plain HTML"

    ```html
    <script type="module" src="/App_Plugins/Merchello/js/storefront/account-portal.js"></script>

    <merchello-account-portal
      api-base="/api/merchello/account"
      login-url="/login"
      checkout-url="/checkout"
      store-key="uk"
      credentials="include">
    </merchello-account-portal>
    ```

### Setup & Security Notes

1. **Umbraco Member Login:** Enable Umbraco Member authentication for your storefront. When a visitor is unauthenticated, `/api/merchello/account/*` returns **`401` JSON** (never an HTML redirect) and `<merchello-account-portal>` displays a sign-in link to `login-url`. A signed-in member without a customer record (nothing ordered yet) gets **`404`** with `code: "no_customer"`, and the portal shows an empty account.
2. **Cross-Origin SPAs:** Configure `Merchello:Cookies` (`SameSite: "None"`), CORS with `.AllowCredentials()`, and Umbraco's `ConfigureApplicationCookie` over HTTPS, then pass `credentials="include"` ([Headless & SPA Guide](../getting-started/headless-spa-guide.md)).
3. **28 Languages & Native RTL:** Strings and `dir="rtl"` resolve automatically via `ICheckoutLocalizationService` (Umbraco Dictionary `Merchello.*` overrides + all 28 Umbraco languages), or via `culture="..."`.
4. **Multi-Store:** Automatically reads `store-key`, `window.merchelloStore.storeKey`, `<meta name="merchello-store">`, or `?storeId=` and sends `X-Merchello-Store` on every API request.

!!! warning "CSRF Protection on Mutating Requests (`StorefrontCsrfValidator`)"
    Every mutating (`POST`, `PUT`, `DELETE`) endpoint under `/api/merchello/account/*` and `/api/merchello/storefront/payment-methods/*` enforces `StorefrontCsrfValidator`. Custom fetch clients and headless SPAs **must** send a non-simple CSRF header (`X-Requested-With: fetch` or `X-Merchello-Csrf`) from a trusted `Origin` / `Referer` (the request's own host, the active store's configured Website URL origin, or an explicit CORS policy with `.AllowCredentials()`). Requests missing the custom header or arriving from an untrusted origin are rejected with **`403 Forbidden`**. The built-in `<merchello-account-portal>` web component adds `X-Requested-With: fetch` automatically.

### Orders Placed Without Signing In

Anybody can create an account with somebody else's email address. So an order that was placed **without signing in** (guest checkout, staff, a draft order or an import) is linked to the account with the same address, but the portal, its totals, its returns, its downloads, its subscriptions and the order confirmation leave it out until the member has **confirmed the address**. The buyer still has the order confirmation, the order status link and the download links in their emails.

- A member confirms the address by setting a password with a link that was emailed to it: an account activation invite or a password reset. The portal offers an **Email me a link** button (`POST /confirm-email`) as long as the profile says `isEmailConfirmed: false`. The **Password Reset** email must be enabled: without it, the answer has `isEmailSent: false` and the portal asks the member to contact you.
- Only orders placed with exactly the confirmed address appear, apart from upper and lower case. An address that a database takes for the same, such as `jo@straße.example` for `jo@strasse.example`, belongs to somebody else. Such an order has a note for you and never appears in the account.
- Until then the account also gets no "verified buyer" mark for such an order, and does not learn about the customer's credit limit.
- Orders placed while signed in are always shown. Orders from before this rule was added stay visible too.
- When you [merge two customers](../customers/gdpr-and-privacy.md#2-execute-merge), the orders of the merged customer appear in the account of the kept customer.
- Keep the email address of the Umbraco member and of the customer the same. A member whose address differs from the customer's cannot confirm it. The profile then says `canConfirmEmail: false` and the portal does not offer the link.

## Account Portal REST API (`/api/merchello/account`)

All routes enforce authenticated Umbraco Member identity and strict customer-ownership checks (`IsAnonymized == false`, `CustomerId` isolation), and all mutating routes enforce `StorefrontCsrfValidator` + per-customer/IP rate limiting:

| Area | Endpoints |
| --- | --- |
| **Profile & Auth** | `GET /profile`, `PUT /profile`, `POST /profile/resend-marketing-confirmation`, `POST /confirm-email`, `POST /change-password`, `POST /sign-out` |
| **Orders** | `GET /orders`, `GET /orders/{id}`, `GET /orders/{invoiceId}/invoice-pdf`, `POST /orders/{id}/reorder` |
| **Returns (RMA)** | `GET /returns` *(returns `X-Total-Count` & `X-Has-More` headers)*, `GET /returns/{id}`, `GET /return-reasons`, `GET /orders/{invoiceId}/return-eligibility`, `POST /orders/{invoiceId}/returns`, `POST /returns/{id}/tracking`, `POST /returns/{id}/cancel` |
| **Addresses** | `GET /addresses`, `GET /addresses/{id}`, `POST /addresses`, `PUT /addresses/{id}`, `POST /addresses/{id}/set-default`, `DELETE /addresses/{id}` |
| **Subscriptions** | `GET /subscriptions`, `GET /subscriptions/{id}`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/skip`, `PUT /subscriptions/{id}/quantity`, `PUT /subscriptions/{id}/shipping-address`, `PUT /subscriptions/{id}/payment-method`, `POST /subscriptions/{id}/portal` |
| **Gift Cards** | `GET /gift-cards` *(anonymous checkout balance check: `POST /api/merchello/checkout/gift-cards/check-balance`)* |
| **Downloads & Cards** | `GET /downloads`, `GET /payment-methods` *(mutations via `/api/merchello/storefront/payment-methods/{providers,setup,confirm,{id}/set-default,{id}}`)* |

## Related Guides

- [Widgets Overview](../widgets/index.md) · [Web Components Reference](../widgets/web-components.md) · [Styling & Recipes](../widgets/recipes-and-styling.md)
- [Storefront, Catalog & Account API](../api/storefront-api.md) · [Headless & SPA Guide](../getting-started/headless-spa-guide.md)
- [Subscriptions](../products/subscriptions.md) · [Gift Cards](../products/gift-cards.md) · [Saved Payment Methods](../payments/saved-payment-methods.md)
