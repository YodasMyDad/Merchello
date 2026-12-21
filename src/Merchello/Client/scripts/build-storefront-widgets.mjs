import { build } from "vite";
import { resolve, dirname } from "path";
import { fileURLToPath } from "url";

const __filename = fileURLToPath(import.meta.url);
const __dirname = dirname(__filename);
const clientRoot = resolve(__dirname, "..");

const widgets = [
  { entry: "src/storefront-widgets/widgets.ts", fileName: "widgets.js" },
  { entry: "src/storefront-widgets/account-portal.element.ts", fileName: "account-portal.js" },
  { entry: "src/storefront-widgets/add-to-cart.element.ts", fileName: "add-to-cart.js" },
  { entry: "src/storefront-widgets/country-switcher.element.ts", fileName: "country-switcher.js" },
  { entry: "src/storefront-widgets/gift-card-balance.element.ts", fileName: "gift-card-balance.js" },
  { entry: "src/storefront-widgets/mini-cart.element.ts", fileName: "mini-cart.js" },
  { entry: "src/storefront-widgets/product-availability.element.ts", fileName: "product-availability.js" },
  { entry: "src/storefront-widgets/product-grid.element.ts", fileName: "product-grid.js" },
  { entry: "src/storefront-widgets/product-search.element.ts", fileName: "product-search.js" },
  { entry: "src/storefront-widgets/upsells.element.ts", fileName: "upsells.js" },
  { entry: "src/storefront-widgets/star-rating.element.ts", fileName: "star-rating.js" },
  { entry: "src/storefront-widgets/product-reviews.element.ts", fileName: "product-reviews.js" },
  { entry: "src/storefront-widgets/reviews-carousel.element.ts", fileName: "reviews-carousel.js" },
  { entry: "src/storefront-widgets/back-in-stock.element.ts", fileName: "back-in-stock.js" },
];

for (const widget of widgets) {
  await build({
    configFile: false,
    root: clientRoot,
    publicDir: false,
    logLevel: "warn",
    define: {
      "process.env.NODE_ENV": JSON.stringify("production"),
    },
    build: {
      lib: {
        entry: resolve(clientRoot, widget.entry),
        formats: ["es"],
        fileName: () => widget.fileName,
      },
      outDir: resolve(clientRoot, "../wwwroot/App_Plugins/Merchello/js/storefront"),
      emptyOutDir: false,
      sourcemap: process.env.MERCHELLO_SOURCEMAPS === "true",
      minify: "esbuild",
      rollupOptions: {
        external: [],
      },
    },
  });
}

console.log(`Built ${widgets.length} drop-in storefront web component bundles into wwwroot/App_Plugins/Merchello/js/storefront/`);
