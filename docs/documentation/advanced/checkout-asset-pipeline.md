---
description: How Merchello builds and serves its backoffice bundle, self-hosted checkout-app.js, Tailwind CSS, static checkout scripts, and 10 standalone IIFE payment adapters.
---

# Checkout Frontend Asset Pipeline

Merchello uses two separate Vite/TypeScript frontend pipelines with different bundling and serving strategies:

| System | Technology | Output URL | Purpose |
| --- | --- | --- | --- |
| **Backoffice UI** | TypeScript, Lit, Vite | `/App_Plugins/Merchello/merchello.js` (+ hashed lazy chunks) | Umbraco admin panel |
| **Checkout runtime** | TypeScript, Light-DOM Lit, DOMPurify, Tailwind CSS (zero CDN) | `/App_Plugins/Merchello/js/checkout/*` and `/App_Plugins/Merchello/css/checkout.css` (stable unhashed URLs) | Storefront checkout pages |

!!! warning
    Never reference hashed backoffice chunk filenames from checkout views, and never edit files under `src/Merchello/wwwroot/App_Plugins/Merchello/` directly — Vite clears `outDir` on every backoffice build.

## Directory Structure

```text
src/Merchello/
  Styles/
    checkout.css                     # Tailwind CSS input
    tailwind.config.js
  Client/
    src/
      bundle.manifests.ts            # Backoffice UI entry point
      checkout/
        entry.ts                     # Compiled to checkout-app.js via vite.checkout.config.ts
        api/                         # checkout-api.ts
        engine/                      # checkout-engine.ts, payment-host.ts, analytics-bridge.ts
        components/                  # Light-DOM Lit elements (<merchello-checkout>, <merchello-payment-return>, etc.)
        adapters/                    # 10 payment adapters compiled to standalone IIFE bundles
          stripe-payment-adapter.ts
          stripe-card-elements-adapter.ts
          stripe-express-adapter.ts
          braintree-payment-adapter.ts
          braintree-express-adapter.ts
          braintree-local-payment-adapter.ts
          paypal-unified-adapter.ts
          worldpay-payment-adapter.ts
          worldpay-express-adapter.ts
          shoppay-payment-adapter.ts
        types/                       # checkout.types.ts, payment-adapter.types.ts
        utils/                       # formatting.ts, script-loader.ts, security.ts, validation.ts
    public/                          # Copied verbatim into wwwroot/App_Plugins/Merchello/
      umbraco-package.json
      img/
        merchello.png
        merchello-tag.png
      js/checkout/
        analytics.js                 # Event emitter (window.MerchelloCheckout)
        confirmation.js              # Order confirmation page helper
        post-purchase.js             # Post-purchase upsell page helper
    scripts/
      build-checkout-adapters.mjs    # Compiles all 10 TS adapters as standalone IIFE scripts
    vite.config.ts                   # Backoffice build
    vite.checkout.config.ts          # Self-contained checkout-app.js build
  wwwroot/App_Plugins/Merchello/     # Generated build output (DO NOT edit)
```

## Build Pipeline

Running `npm run build` inside `src/Merchello/Client` executes three scripts (`package.json`):

1. `npm run test:run` — Vitest unit and component tests (including checkout engine, components, and payment adapters).
2. `npm run build:backoffice` (`tsc && vite build`) — bundles `src/bundle.manifests.ts` into `merchello.js` + hashed chunks, externalizes `/^@umbraco/`, clears `../wwwroot/App_Plugins/Merchello` (`emptyOutDir: true`), and copies `Client/public/` verbatim (`publicDir: "public"`).
3. `npm run build:checkout` — runs three sequential steps without clearing `outDir`:
   - `vite build --config vite.checkout.config.ts` → compiles `src/checkout/entry.ts` (bundling Lit + DOMPurify, zero `@umbraco/*` or CDN dependencies) into `wwwroot/App_Plugins/Merchello/js/checkout/checkout-app.js`.
   - `node scripts/build-checkout-adapters.mjs` → compiles all 10 TypeScript payment adapters into standalone IIFE bundles under `wwwroot/App_Plugins/Merchello/js/checkout/adapters/*.js`.
   - `npx tailwindcss ...` → compiles `Styles/checkout.css` into `wwwroot/App_Plugins/Merchello/css/checkout.css`.

```typescript
// src/Merchello/Client/vite.checkout.config.ts (excerpt)
export default defineConfig({
  publicDir: false,
  build: {
    lib: {
      entry: resolve(__dirname, "src/checkout/entry.ts"),
      formats: ["es"],
      fileName: () => "checkout-app.js",
    },
    outDir: "../wwwroot/App_Plugins/Merchello/js/checkout",
    emptyOutDir: false,
    sourcemap: true,
    minify: "esbuild",
    rollupOptions: { external: [] },
  },
});
```

All checkout runtime assets keep stable, unhashed URLs:

- `/App_Plugins/Merchello/js/checkout/checkout-app.js`
- `/App_Plugins/Merchello/js/checkout/adapters/{provider}-adapter.js`
- `/App_Plugins/Merchello/js/checkout/analytics.js` (plus `confirmation.js`, `post-purchase.js`)
- `/App_Plugins/Merchello/css/checkout.css`
- `/App_Plugins/Merchello/img/merchello.png`

## Checkout Entry Point (`checkout-app.js`)

The checkout Razor layout (`_Layout.cshtml`) loads `/App_Plugins/Merchello/js/checkout/checkout-app.js` as a self-hosted ES module (zero CDN imports) alongside `/App_Plugins/Merchello/css/checkout.css` and `/App_Plugins/Merchello/js/checkout/analytics.js`. `SinglePage.cshtml` embeds canonical initial state in a JSON `<script>` tag and mounts `<merchello-checkout>`:

```html
<script id="checkout-initial-data" type="application/json">
    @Html.Raw(JsonSerializer.Serialize(initialPayload, jsonOptions))
</script>
<merchello-checkout data-script-id="checkout-initial-data"></merchello-checkout>
```

On load, `checkout-app.js`:

1. Initializes the public analytics/event bridge (`window.MerchelloCheckout`).
2. Registers the Light-DOM Lit custom elements (`<merchello-checkout>`, `<merchello-payment-return>`, `<merchello-password-reset>`).
3. Parses `#checkout-initial-data` from `textContent`, hydrates `CheckoutEngine`, and renders contact, delivery, shipping, express checkout, payment, and order summary sections in Light DOM so Tailwind styles apply directly.

## Payment Adapters & Static Assets

- **Payment adapters** compile from `src/checkout/adapters/*.ts` into standalone IIFE bundles so each provider's third-party SDK loads lazily on demand. Custom payment adapters register onto `window.MerchelloPaymentAdapters` / `window.MerchelloExpressAdapters` (or via `window.MerchelloCheckout.registerAdapter` / `registerExpressAdapter`).
- **Cross-origin / headless SPA reuse:** Headless SPAs that load Merchello's compiled IIFE payment adapters against a separate API origin can set `window.MerchelloPayment = { apiBaseUrl: "https://api.example.com", ... }`. All adapter `fetch()` calls default to `credentials: "include"`, resolve relative `/api/merchello/*` paths via `apiBaseUrl`, and allow the resolved API origin for WorldPay 3DS return `postMessage` events. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md).
- **Static scripts & images** live in `Client/public/` (`analytics.js`, `confirmation.js`, `post-purchase.js`, `img/*`) and are copied into `wwwroot/App_Plugins/Merchello/` by `build:backoffice`.

### Making Changes

1. Edit checkout TypeScript/Lit code under `src/Merchello/Client/src/checkout/`, static scripts/images under `src/Merchello/Client/public/`, or styles in `src/Merchello/Styles/checkout.css`.
2. Rebuild from `src/Merchello/Client`:
   ```bash
   npm run build
   ```
3. Verify the updated files appear in `src/Merchello/wwwroot/App_Plugins/Merchello/` and refresh the page.

## Troubleshooting

| Symptom | Cause / Fix |
| --- | --- |
| `checkout-app.js` or adapter returns `404` | Run `npm run build` (or `npm run build:checkout`) in `src/Merchello/Client` — `build:backoffice` clears `outDir` before `build:checkout` repopulates it. |
| `analytics.js` or image returns `404` | Verify the source file exists in `Client/public/`, then run `npm run build`. |
| Checkout CSS missing or stale | Run `npm run build` (or `npm run build:checkout`) in `src/Merchello/Client`. |
| JS/TS edits not reflected | Rebuild from `src/Merchello/Client` (`build:backoffice` followed by `build:checkout`). |

## Key Files

| File | Purpose |
| --- | --- |
| `src/Merchello/Client/vite.config.ts` | Backoffice Vite build & `publicDir` configuration |
| `src/Merchello/Client/vite.checkout.config.ts` | Self-contained `checkout-app.js` Vite build |
| `src/Merchello/Client/scripts/build-checkout-adapters.mjs` | IIFE compiler for the 10 built-in payment adapters |
| `src/Merchello/Client/package.json` | Build scripts (`build`, `build:backoffice`, `build:checkout`) |
| `src/Merchello/Client/src/checkout/entry.ts` | Checkout ES module entry point |
| `src/Merchello/Client/src/checkout/adapters/` | Payment provider adapter TypeScript sources |
| `src/Merchello/Client/public/` | Static helper scripts (`analytics.js`, `confirmation.js`, `post-purchase.js`) and images |
| `src/Merchello/Styles/checkout.css` | Tailwind CSS input for checkout |
| `src/Merchello/Client/src/bundle.manifests.ts` | Backoffice UI entry point |

## Related Guides

- [Customizing Checkout Views](../checkout/checkout-razor.md)
- [Creating Custom Payment Providers](../extending/creating-payment-providers.md)
- [Backoffice Overview](../backoffice/backoffice-overview.md)
