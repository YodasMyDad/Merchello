---
description: How Merchello builds and serves its backoffice bundle, self-hosted checkout-app.js, Tailwind CSS, storefront drop-in widgets, static checkout scripts, and 11 standalone IIFE payment adapters.
---

# Checkout & Storefront Asset Pipeline

Merchello uses three Vite/esbuild frontend pipelines in `src/Merchello/Client` targeting `src/Merchello/wwwroot/App_Plugins/Merchello/`:

| Pipeline | Script | Technology | Output URL | Purpose |
| --- | --- | --- | --- | --- |
| **Backoffice UI** | `npm run build:backoffice` | TypeScript, Lit, Vite | `/App_Plugins/Merchello/merchello.js` (+ hashed lazy chunks) & static `Client/public/` assets (incl. `css/widgets.css`) | Umbraco admin panel & static storefront assets |
| **Checkout runtime** | `npm run build:checkout` | Light-DOM Lit, TS, DOMPurify, Tailwind CSS (zero CDN) | `/App_Plugins/Merchello/js/checkout/*`, `/App_Plugins/Merchello/css/checkout.css` (unhashed) | Storefront checkout & 11 IIFE payment adapters |
| **Storefront widgets** | `npm run build:widgets` | Lit Web Components | `/App_Plugins/Merchello/js/storefront/*.js` (**14** unhashed JS bundles: `widgets.js` + **13** individual widgets) | All 13 drop-in `<merchello-*>` storefront widgets |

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
      storefront-widgets/            # 13 drop-in <merchello-*> Lit web components (JS only)
    public/                          # Copied verbatim into wwwroot/App_Plugins/Merchello/ by build:backoffice
      umbraco-package.json
      css/widgets.css                # Shared storefront widget stylesheet & CSS custom property tokens
      img/{merchello,merchello-tag}.png
      js/checkout/{analytics,confirmation,post-purchase}.js
    scripts/
      build-checkout-adapters.mjs    # Compiles all 11 TS adapters as standalone IIFE scripts
      build-storefront-widgets.mjs   # Compiles widgets.js + 13 individual *.js bundles (unhashed, JS only)
    vite.config.ts                   # Backoffice build
    vite.checkout.config.ts          # Self-contained checkout-app.js build
  wwwroot/App_Plugins/Merchello/     # Generated build output (DO NOT edit)
```

## Build Pipeline (`npm run build`)

Running `npm run build` inside `src/Merchello/Client` runs in order:

1. `npm run test:run`: Vitest unit and component tests (checkout engine, components, adapters, backoffice).
2. `npm run build:backoffice` (`tsc && vite build`): bundles `src/bundle.manifests.ts` into `merchello.js` + hashed chunks, externalizes `/^@umbraco/`, clears `../wwwroot/App_Plugins/Merchello` (`emptyOutDir: true`), and copies `Client/public/` verbatim (including `css/widgets.css`, `js/checkout/{analytics,confirmation,post-purchase}.js`, and `img/*`).
3. `npm run build:checkout` (does not clear `outDir`):
   - `vite build --config vite.checkout.config.ts` → self-contained `wwwroot/App_Plugins/Merchello/js/checkout/checkout-app.js` (bundles Lit + DOMPurify, zero `@umbraco/*` or CDN deps).
   - `node scripts/build-checkout-adapters.mjs` → 11 standalone IIFE bundles under `wwwroot/App_Plugins/Merchello/js/checkout/adapters/*.js`.
   - `npx tailwindcss ...` → `wwwroot/App_Plugins/Merchello/css/checkout.css`.
4. `npm run build:widgets` (`node scripts/build-storefront-widgets.mjs`): emits **14** unhashed ES module JS bundles into `wwwroot/App_Plugins/Merchello/js/storefront/` — `widgets.js` (all-in-one) plus the **13** individual widget modules (`account-portal`, `add-to-cart`, `back-in-stock`, `country-switcher`, `gift-card-balance`, `mini-cart`, `product-availability`, `product-grid`, `product-reviews`, `product-search`, `reviews-carousel`, `star-rating`, `upsells`). *(JS only — `widgets.css` lives in `Client/public/css/widgets.css` and is copied by `build:backoffice`; see [Storefront Widgets Overview](../widgets/index.md).)*

**Developer workflow & source maps:**
- Use `npm run watch` for iterative Backoffice work (runs an initial `build:backoffice`, `build:checkout`, and `build:widgets`, then watches the Backoffice bundle with `--no-emptyOutDir` so checkout and widget outputs stay intact).
- Set `MERCHELLO_SOURCEMAPS=true` before running builds to emit source maps across all four Vite/esbuild outputs (`vite.config.ts`, `vite.checkout.config.ts`, `build-checkout-adapters.mjs`, and `build-storefront-widgets.mjs`).

**Stable unhashed runtime URLs:**
- `/App_Plugins/Merchello/js/checkout/checkout-app.js`
- `/App_Plugins/Merchello/js/checkout/adapters/{provider}-adapter.js`
- `/App_Plugins/Merchello/js/checkout/{analytics,confirmation,post-purchase}.js`
- `/App_Plugins/Merchello/css/checkout.css`
- `/App_Plugins/Merchello/js/storefront/widgets.js` (and 13 individual `/App_Plugins/Merchello/js/storefront/{widget}.js` modules)
- `/App_Plugins/Merchello/css/widgets.css` *(copied from `Client/public/css/widgets.css` by `build:backoffice`)*
- `/App_Plugins/Merchello/img/merchello.png`

The pages add `?v=<package version>` to these URLs, so a browser loads the new file after an upgrade and nobody has to clear a cache.

## Checkout Entry Point & Payment Adapters

`_Layout.cshtml` loads `checkout-app.js` (ES module), `checkout.css`, and `analytics.js`. `SinglePage.cshtml` embeds canonical initial state in a JSON `<script>` tag and mounts `<merchello-checkout>`:

```html
<script id="checkout-initial-data" type="application/json">
    @Html.Raw(JsonSerializer.Serialize(initialPayload, jsonOptions))
</script>
<merchello-checkout data-script-id="checkout-initial-data"></merchello-checkout>
```

On load, `checkout-app.js` initializes `window.MerchelloCheckout`, registers **4** Light-DOM Lit elements (`<merchello-checkout>`, `<merchello-payment-return>`, `<merchello-password-reset>`, and `<merchello-account-activation>`), parses `#checkout-initial-data`, hydrates `CheckoutEngine`, and renders in Light DOM so Tailwind styles apply directly.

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
