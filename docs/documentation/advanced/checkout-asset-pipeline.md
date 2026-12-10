---
description: How Merchello builds and serves its backoffice bundle, self-hosted checkout-app.js, Tailwind CSS, storefront drop-in widgets, static checkout scripts, and 11 standalone IIFE payment adapters.
---

# Checkout & Storefront Asset Pipeline

Merchello uses three Vite/esbuild frontend pipelines in `src/Merchello/Client` targeting `src/Merchello/wwwroot/App_Plugins/Merchello/`:

| Pipeline | Script | Technology | Output URL | Purpose |
| --- | --- | --- | --- | --- |
| **Backoffice UI** | `npm run build:backoffice` | TypeScript, Lit, Vite | `/App_Plugins/Merchello/merchello.js` (+ hashed lazy chunks) | Umbraco admin panel |
| **Checkout runtime** | `npm run build:checkout` | Light-DOM Lit, TS, DOMPurify, Tailwind CSS (zero CDN) | `/App_Plugins/Merchello/js/checkout/*`, `/App_Plugins/Merchello/css/checkout.css` (unhashed) | Storefront checkout & 11 IIFE payment adapters |
| **Storefront widgets** | `npm run build:widgets` | Lit Web Components + CSS tokens | `/App_Plugins/Merchello/js/storefront/*.js` (**10** unhashed bundles: `widgets.js` + 9 individual widgets) &amp; `/App_Plugins/Merchello/css/widgets.css` | All 9 drop-in `<merchello-*>` storefront widgets |

!!! warning
    Never reference hashed backoffice chunk filenames from storefront/checkout views, and never edit files under `src/Merchello/wwwroot/App_Plugins/Merchello/` directly; `build:backoffice` clears `outDir` on every run.

## Directory Structure

```text
src/Merchello/
  Styles/
    checkout.css                     # Tailwind CSS input (+ tailwind.config.js)
  Client/
    src/
      bundle.manifests.ts            # Backoffice UI entry point
      checkout/                      # Light-DOM Lit checkout app + 11 IIFE adapters
        entry.ts                     # Compiled to checkout-app.js via vite.checkout.config.ts
        api/ engine/ components/ types/ utils/
        adapters/                    # stripe-{payment,card-elements,express}, braintree-{payment,express,local-payment},
                                     # paypal-unified, worldpay-{payment,express}, shoppay-payment, opayo-payment
      storefront-widgets/            # 9 drop-in <merchello-*> Lit web components + widgets.css
    public/                          # Copied verbatim into wwwroot/App_Plugins/Merchello/
      umbraco-package.json
      img/{merchello,merchello-tag}.png
      js/checkout/{analytics,confirmation,post-purchase}.js
    scripts/
      build-checkout-adapters.mjs    # Compiles all 11 TS adapters as standalone IIFE scripts
      build-storefront-widgets.mjs   # Compiles widgets.js + 9 individual *.js bundles & widgets.css (unhashed)
    vite.config.ts                   # Backoffice build
    vite.checkout.config.ts          # Self-contained checkout-app.js build
  wwwroot/App_Plugins/Merchello/     # Generated build output (DO NOT edit)
```

## Build Pipeline (`npm run build`)

Running `npm run build` inside `src/Merchello/Client` runs in order:

1. `npm run test:run`: Vitest unit and component tests (checkout engine, components, adapters, backoffice).
2. `npm run build:backoffice` (`tsc && vite build`): bundles `src/bundle.manifests.ts` into `merchello.js` + hashed chunks, externalizes `/^@umbraco/`, clears `../wwwroot/App_Plugins/Merchello` (`emptyOutDir: true`), and copies `Client/public/` verbatim.
3. `npm run build:checkout` (does not clear `outDir`):
   - `vite build --config vite.checkout.config.ts` → self-contained `wwwroot/App_Plugins/Merchello/js/checkout/checkout-app.js` (bundles Lit + DOMPurify, zero `@umbraco/*` or CDN deps).
   - `node scripts/build-checkout-adapters.mjs` → 11 standalone IIFE bundles under `wwwroot/App_Plugins/Merchello/js/checkout/adapters/*.js`.
   - `npx tailwindcss ...` → `wwwroot/App_Plugins/Merchello/css/checkout.css`.
4. `npm run build:widgets` (`node scripts/build-storefront-widgets.mjs`): emits unhashed `wwwroot/App_Plugins/Merchello/js/storefront/widgets.js` (all-in-one), the 9 individual widget modules (`account-portal`, `add-to-cart`, `country-switcher`, `gift-card-balance`, `mini-cart`, `product-availability`, `product-grid`, `product-search`, `upsells`), and `wwwroot/App_Plugins/Merchello/css/widgets.css` (see [Storefront Widgets Overview](../widgets/index.md)).

**Stable unhashed runtime URLs:**
- `/App_Plugins/Merchello/js/checkout/checkout-app.js`
- `/App_Plugins/Merchello/js/checkout/adapters/{provider}-adapter.js`
- `/App_Plugins/Merchello/js/checkout/{analytics,confirmation,post-purchase}.js`
- `/App_Plugins/Merchello/css/checkout.css`
- `/App_Plugins/Merchello/js/storefront/widgets.js` (and 9 individual `/App_Plugins/Merchello/js/storefront/{widget}.js` modules)
- `/App_Plugins/Merchello/css/widgets.css`
- `/App_Plugins/Merchello/img/merchello.png`

## Checkout Entry Point & Payment Adapters

`_Layout.cshtml` loads `checkout-app.js` (ES module), `checkout.css`, and `analytics.js`. `SinglePage.cshtml` embeds canonical initial state in a JSON `<script>` tag and mounts `<merchello-checkout>`:

```html
<script id="checkout-initial-data" type="application/json">
    @Html.Raw(JsonSerializer.Serialize(initialPayload, jsonOptions))
</script>
<merchello-checkout data-script-id="checkout-initial-data"></merchello-checkout>
```

On load, `checkout-app.js` initializes `window.MerchelloCheckout`, registers Light-DOM Lit elements (`<merchello-checkout>`, `<merchello-payment-return>`, `<merchello-password-reset>`), parses `#checkout-initial-data`, hydrates `CheckoutEngine`, and renders in Light DOM so Tailwind styles apply directly.

- **Payment adapters** compile to standalone IIFE bundles so each third-party SDK loads lazily. Custom adapters register onto `window.MerchelloPaymentAdapters` / `window.MerchelloExpressAdapters` (or via `window.MerchelloCheckout.registerAdapter` / `registerExpressAdapter`).
- **Cross-origin / headless SPA reuse:** Set `window.MerchelloPayment = { apiBaseUrl: "https://api.example.com", ... }`. All adapter `fetch()` calls default to `credentials: "include"`, resolve `/api/merchello/*` via `apiBaseUrl`, and allow the resolved API origin for WorldPay 3DS `postMessage` events (see [Headless & SPA Guide](../getting-started/headless-spa-guide.md)).

## Troubleshooting

| Symptom | Cause / Fix |
| --- | --- |
| `checkout-app.js`, adapter, widget, or CSS returns `404` | Run `npm run build` in `src/Merchello/Client`; `build:backoffice` clears `outDir` before `build:checkout` and `build:widgets` repopulate it. |
| `analytics.js` or image returns `404` | Verify source exists in `Client/public/`, then run `npm run build`. |
| JS/TS edits not reflected | Rebuild from `src/Merchello/Client` (`npm run build`) and hard-refresh. |

## Related Guides

- [Customizing Checkout Views](../checkout/checkout-razor.md) | [Storefront Widgets Overview](../widgets/index.md) | [Customer Account Portal](../storefront/drop-in-widgets.md)
- [Creating Custom Payment Providers](../extending/creating-payment-providers.md) | [Backoffice Overview](../backoffice/backoffice-overview.md)
