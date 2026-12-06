# Checkout Frontend Asset Pipeline

Merchello uses two separate frontend pipelines with different build and serving strategies:

| System | Technology | Output URL | Purpose |
| --- | --- | --- | --- |
| **Backoffice UI** | TypeScript, Lit, Vite | `/App_Plugins/Merchello/merchello.js` (+ hashed lazy chunks) | Umbraco admin panel |
| **Checkout runtime** | Plain ES-module JS, Alpine.js, Tailwind CSS | `/App_Plugins/Merchello/js/checkout/*` and `/App_Plugins/Merchello/css/checkout.css` (stable URLs) | Storefront checkout pages |

!!! warning
    Never reference hashed backoffice chunk filenames from checkout views, and never edit files under `src/Merchello/wwwroot/App_Plugins/Merchello/` directly — Vite clears `outDir` on every build.

## Directory Structure

```text
src/Merchello/
  Styles/
    checkout.css                     # Tailwind CSS input
    tailwind.config.js
  Client/
    public/                          # Copied verbatim into wwwroot/App_Plugins/Merchello/
      umbraco-package.json
      img/
        merchello.png
        merchello-tag.png
      js/checkout/
        index.js                     # Main checkout ES module entry point
        payment.js                   # Payment form rendering & flow
        confirmation.js              # Order confirmation page
        post-purchase.js             # Post-purchase upsell page
        analytics.js                 # Checkout analytics
        single-page-analytics.js     # Single-page checkout analytics
        adapters/
          adapter-interface.js       # Shared adapter contract
          stripe-payment-adapter.js
          stripe-card-elements-adapter.js
          stripe-express-adapter.js
          braintree-payment-adapter.js
          braintree-express-adapter.js
          braintree-local-payment-adapter.js
          paypal-unified-adapter.js
          worldpay-payment-adapter.js
          worldpay-express-adapter.js
        components/                  # Alpine.js components (address, shipping, payment, express, summary, single-page)
        services/                    # api.js, error-boundary.js, logger.js, validation.js
        stores/                      # checkout.store.js
        utils/                       # announcer.js, debounce.js, formatters.js, payment-errors.js, regions.js, security.js
    src/                             # Backoffice TypeScript/Lit source (entry: bundle.manifests.ts)
    vite.config.ts
  wwwroot/App_Plugins/Merchello/     # Generated build output (DO NOT edit)
```

## Build Pipeline

Running `npm run build` inside `src/Merchello/Client` executes three scripts (`package.json`):

1. `npm run test:run` — Vitest unit/component tests.
2. `npm run build:backoffice` (`tsc && vite build`) — bundles `src/bundle.manifests.ts` into `merchello.js` + hashed chunks, externalizes `/^@umbraco/`, clears `../wwwroot/App_Plugins/Merchello` (`emptyOutDir: true`), and copies `Client/public/` verbatim (`publicDir: "public"`).
3. `npm run build:checkout` — compiles `Styles/checkout.css` via Tailwind CSS into `../wwwroot/App_Plugins/Merchello/css/checkout.css`.

```typescript
// src/Merchello/Client/vite.config.ts (excerpt)
export default defineConfig({
  publicDir: "public",
  build: {
    lib: { entry: "src/bundle.manifests.ts", formats: ["es"], fileName: "merchello" },
    outDir: "../wwwroot/App_Plugins/Merchello",
    emptyOutDir: true,
    sourcemap: true,
    rollupOptions: { external: [/^@umbraco/] },
  },
});
```

Because `Client/public/` is copied verbatim, checkout scripts and images keep stable, unhashed URLs:

- `/App_Plugins/Merchello/js/checkout/index.js` (and `payment.js`, `confirmation.js`, `post-purchase.js`, `analytics.js`)
- `/App_Plugins/Merchello/js/checkout/adapters/{provider}-adapter.js`
- `/App_Plugins/Merchello/css/checkout.css`
- `/App_Plugins/Merchello/img/merchello.png`

## Checkout Entry Point (`index.js`)

The checkout Razor layout (`_Layout.cshtml`) declares an ES `<script type="importmap">` for `alpinejs` and `@alpinejs/collapse`, loads `/App_Plugins/Merchello/css/checkout.css`, and loads `/App_Plugins/Merchello/js/checkout/index.js` as a module. The view embeds initial state in a JSON `<script>` tag read via `element.textContent`:

```html
<script id="checkout-initial-data" type="application/json">
    @Html.Raw(JsonSerializer.Serialize(checkoutInitialData))
</script>
<script type="module" src="/App_Plugins/Merchello/js/checkout/index.js"></script>
```

On load, `index.js`:

1. Installs the global error boundary and exposes `window.MerchelloLogger`.
2. Imports Alpine.js + `@alpinejs/collapse` and registers the collapse plugin.
3. Parses `#checkout-initial-data` from `textContent` and initializes the Alpine `checkout` store.
4. Registers all checkout Alpine components before `Alpine.start()` to prevent race conditions.
5. Fires `loadGoogleAutoDiscount()` (non-blocking) and calls `Alpine.start()`.

## Payment Adapters & Static Assets

- **Payment adapters** implement the contract in `adapters/adapter-interface.js` (form rendering, card tokenization, express checkout, and provider SDK integration). They are loaded dynamically at runtime as unbundled ES modules so provider SDKs load independently.
- **Images & logos** live in `Client/public/img/` and are referenced at `/App_Plugins/Merchello/img/<file>`.

### Making Changes

1. Edit or add checkout JS under `src/Merchello/Client/public/js/checkout/`, images under `Client/public/img/`, or checkout styles in `src/Merchello/Styles/checkout.css`.
2. Rebuild from `src/Merchello/Client`:
   ```bash
   npm run build
   ```
3. Verify the updated files appear in `src/Merchello/wwwroot/App_Plugins/Merchello/` and refresh the page.

## Troubleshooting

| Symptom | Cause / Fix |
| --- | --- |
| Checkout JS or image returns `404` | Verify the source file exists in `Client/public/`, then run `npm run build`. |
| Checkout CSS missing or stale | Run `npm run build` (or `npm run build:checkout`) in `src/Merchello/Client`. |
| JS/TS edits not reflected | Rebuild from `src/Merchello/Client` (`emptyOutDir: true` refreshes the full output directory). |

## Key Files

| File | Purpose |
| --- | --- |
| `src/Merchello/Client/vite.config.ts` | Vite build & `publicDir` configuration |
| `src/Merchello/Client/package.json` | Build scripts (`build`, `build:backoffice`, `build:checkout`) |
| `src/Merchello/Client/public/js/checkout/index.js` | Checkout ES module entry point |
| `src/Merchello/Client/public/js/checkout/adapters/` | Payment provider adapters |
| `src/Merchello/Client/public/img/` | Plugin logos and static images |
| `src/Merchello/Styles/checkout.css` | Tailwind CSS input for checkout |
| `src/Merchello/Client/src/bundle.manifests.ts` | Backoffice UI entry point |
