---
title: Customer Account Portal
description: Drop-in Umbraco Member self-service Customer Account Portal (<merchello-account-portal>) and authenticated REST API (/api/merchello/account/*) for orders, reorders, subscriptions, addresses, gift cards, saved cards, and digital downloads.
---

# Customer Account Portal

<p class="merch-lead">
  Give signed-in Umbraco Members a complete self-service account portal—Orders &amp; 1-click Reorder, Subscriptions, Address Book CRUD, Profile, Gift Cards, Digital Downloads, and Saved Payment Methods—with a single Razor ViewComponent or HTML tag.
</p>

!!! tip "Looking for all 21 Storefront Widgets?"
    `<merchello-account-portal>` is one of **9 self-hosted Web Components** and **12 customizable Razor Widgets** shipped with Merchello. For `<merchello-mini-cart>`, `<merchello-product-search>`, `<merchello-country-switcher>`, `<merchello-add-to-cart>`, `<merchello-product-grid>`, `<merchello-upsells>`, `<merchello-gift-card-balance>`, and SSR Razor widgets, see the **[Storefront Widgets Overview](../widgets/index.md)**.

## Architecture

```mermaid
flowchart LR
    AP["&lt;merchello-account-portal&gt;<br/>/App_Plugins/Merchello/js/storefront/account-portal.js"] --> AccountAPI["/api/merchello/account/*<br/>(Umbraco Member Auth)"]
    AccountAPI --> Guard["Customer Ownership &amp;<br/>IsAnonymized == false Guard"]
    AccountAPI --> StoreCtx["IStoreContext<br/>(Store, Market, Currency, Culture)"]
    AP -.->|"Reorder emits merchello:cart-updated"| MiniCart["&lt;merchello-mini-cart&gt; / /checkout"]
```

## Included Portal Tabs (7)

1. **Orders:** Paginated order history ("Load more"), itemized receipts with full financial breakdown (subtotal, discount, shipping, payment fee, tax, total) and billing/shipping addresses, **PDF Invoice download**, tracking numbers, and **1-click Reorder** (adds items back to the active basket and dispatches `merchello:cart-updated`).
2. **Subscriptions:** View recurring plans across Stripe, PayPal, and Braintree; pause, resume, cancel, or launch the hosted provider billing portal.
3. **Addresses:** Create, edit, delete, and set default shipping/billing addresses with populated Country &amp; Region/State dropdowns plus company, line 2, and phone fields, reused automatically in `/checkout`.
4. **Profile &amp; Account Security:** Update member contact details, marketing preferences, and change password directly in-portal; sign out cleanly from the portal header (with optional `logout-redirect-url` and automatic safe `returnUrl` preservation on sign-in links).
5. **Gift Cards:** View customer-assigned gift cards, balances, and expiration dates.
6. **Digital Downloads:** Re-download purchased digital products via signed HMAC tokens.
7. **Saved Payment Methods:** Add new cards/wallets (Stripe SetupIntent, Braintree Drop-in, PayPal Vault redirect, or custom providers), set default, and remove saved methods with inline confirmation (see [Saved Payment Methods](../payments/saved-payment-methods.md)).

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

### Setup &amp; Security Notes

1. **Umbraco Member Login:** Enable Umbraco Member authentication for your storefront. When a visitor is unauthenticated, `/api/merchello/account/*` returns **`401` JSON** (never an HTML redirect) and `<merchello-account-portal>` displays a sign-in link to `login-url`.
2. **Cross-Origin SPAs:** Configure `Merchello:Cookies` (`SameSite: "None"`), CORS with `.AllowCredentials()`, and Umbraco's `ConfigureApplicationCookie` over HTTPS, then pass `credentials="include"` ([Headless &amp; SPA Guide](../getting-started/headless-spa-guide.md)).
3. **28 Languages &amp; Native RTL:** Strings and `dir="rtl"` resolve automatically via `ICheckoutLocalizationService` (Umbraco Dictionary `Merchello.*` overrides + all 28 Umbraco languages), or via `culture="..."`.
4. **Multi-Store:** Automatically reads `store-key`, `window.merchelloStore.storeKey`, `<meta name="merchello-store">`, or `?storeId=` and sends `X-Merchello-Store` on every API request.

## Account Portal REST API (`/api/merchello/account`)

All routes enforce authenticated Umbraco Member identity and strict customer-ownership checks (`IsAnonymized == false`, `CustomerId` isolation):

| Area | Endpoints |
| --- | --- |
| **Profile &amp; Auth** | `GET /profile`, `PUT /profile`, `POST /change-password`, `POST /sign-out` |
| **Orders** | `GET /orders`, `GET /orders/{id}`, `GET /orders/{invoiceId}/invoice-pdf`, `POST /orders/{id}/reorder` |
| **Addresses** | `GET /addresses`, `POST /addresses`, `PUT /addresses/{id}`, `POST /addresses/{id}/set-default`, `DELETE /addresses/{id}` |
| **Subscriptions** | `GET /subscriptions`, `GET /subscriptions/{id}`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/portal` |
| **Gift Cards** | `GET /gift-cards` *(anonymous checkout balance check: `POST /api/merchello/checkout/gift-cards/check-balance`)* |
| **Downloads &amp; Cards** | `GET /downloads`, `GET /payment-methods` *(mutations via `/api/merchello/storefront/payment-methods/{providers,setup,confirm,{id}/set-default,{id}}`)* |

## Related Guides

- [Widgets Overview](../widgets/index.md) &middot; [Web Components Reference](../widgets/web-components.md) &middot; [Styling &amp; Recipes](../widgets/recipes-and-styling.md)
- [Storefront, Catalog &amp; Account API](../api/storefront-api.md) &middot; [Headless &amp; SPA Guide](../getting-started/headless-spa-guide.md)
- [Subscriptions](../products/subscriptions.md) &middot; [Gift Cards](../products/gift-cards.md) &middot; [Saved Payment Methods](../payments/saved-payment-methods.md)
