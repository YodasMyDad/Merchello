import { defineConfig } from "vite";
import { resolve } from "path";

export default defineConfig({
  // Keep legacy checkout JS and plugin images in Client/public so Vite copies
  // them into ../wwwroot/App_Plugins/Merchello on each build.
  publicDir: "public",
  resolve: {
    alias: {
      "@abandoned-checkouts": resolve(__dirname, "src/abandoned-checkouts"),
      "@address-lookup-providers": resolve(__dirname, "src/address-lookup-providers"),
      "@ai": resolve(__dirname, "src/ai"),
      "@api": resolve(__dirname, "src/api"),
      "@analytics": resolve(__dirname, "src/analytics"),
      "@automate": resolve(__dirname, "src/automate"),
      "@collections": resolve(__dirname, "src/collections"),
      "@customers": resolve(__dirname, "src/customers"),
      "@discounts": resolve(__dirname, "src/discounts"),
      "@draft-orders": resolve(__dirname, "src/draft-orders"),
      "@email": resolve(__dirname, "src/email"),
      "@entrypoints": resolve(__dirname, "src/entrypoints"),
      "@exchange-rate-providers": resolve(__dirname, "src/exchange-rate-providers"),
      "@extensions": resolve(__dirname, "src/extensions"),
      "@filters": resolve(__dirname, "src/filters"),
      "@fulfilment-providers": resolve(__dirname, "src/fulfilment-providers"),
      "@gift-cards": resolve(__dirname, "src/gift-cards"),
      "@health-checks": resolve(__dirname, "src/health-checks"),
      "@localization": resolve(__dirname, "src/localization"),
      "@markets": resolve(__dirname, "src/markets"),
      "@mcp": resolve(__dirname, "src/mcp"),
      "@notifications": resolve(__dirname, "src/notifications"),
      "@orders": resolve(__dirname, "src/orders"),
      "@outstanding": resolve(__dirname, "src/outstanding"),
      "@payment-providers": resolve(__dirname, "src/payment-providers"),
      "@permissions": resolve(__dirname, "src/permissions"),
      "@product-feed": resolve(__dirname, "src/product-feed"),
      "@product-import-export": resolve(__dirname, "src/product-import-export"),
      "@property-editors": resolve(__dirname, "src/property-editors"),
      "@product-types": resolve(__dirname, "src/product-types"),
      "@products": resolve(__dirname, "src/products"),
      "@providers": resolve(__dirname, "src/providers"),
      "@returns": resolve(__dirname, "src/returns"),
      "@reviews": resolve(__dirname, "src/reviews"),
      "@seed-data": resolve(__dirname, "src/seed-data"),
      "@section": resolve(__dirname, "src/section"),
      "@settings": resolve(__dirname, "src/settings"),
      "@setup": resolve(__dirname, "src/setup"),
      "@shared": resolve(__dirname, "src/shared"),
      "@shipping": resolve(__dirname, "src/shipping"),
      "@stores": resolve(__dirname, "src/stores"),
      "@subscriptions": resolve(__dirname, "src/subscriptions"),
      "@suppliers": resolve(__dirname, "src/suppliers"),
      "@tax": resolve(__dirname, "src/tax"),
      "@tree": resolve(__dirname, "src/tree"),
      "@upgrade": resolve(__dirname, "src/upgrade"),
      "@upsells": resolve(__dirname, "src/upsells"),
      "@warehouses": resolve(__dirname, "src/warehouses"),
      "@webhooks": resolve(__dirname, "src/webhooks"),
    },
  },
  build: {
    lib: {
      entry: "src/bundle.manifests.ts", // Bundle registers one or more manifests
      formats: ["es"],
      fileName: "merchello",
    },
    outDir: "../wwwroot/App_Plugins/Merchello", // your web component will be saved in this location
    emptyOutDir: true,
    sourcemap: process.env.MERCHELLO_SOURCEMAPS === "true",
    rollupOptions: {
      external: [/^@umbraco/],
    },
  },
});
