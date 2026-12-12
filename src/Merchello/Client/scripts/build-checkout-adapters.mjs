import { build } from "vite";
import { resolve, dirname } from "path";
import { fileURLToPath } from "url";

const __filename = fileURLToPath(import.meta.url);
const __dirname = dirname(__filename);
const clientRoot = resolve(__dirname, "..");

const adapters = [
  { name: "braintree-payment-adapter", globalName: "MerchelloBraintreePaymentAdapter" },
  { name: "braintree-local-payment-adapter", globalName: "MerchelloBraintreeLocalPaymentAdapter" },
  { name: "braintree-express-adapter", globalName: "MerchelloBraintreeExpressAdapter" },
  { name: "paypal-unified-adapter", globalName: "MerchelloPayPalUnifiedAdapter" },
  { name: "stripe-payment-adapter", globalName: "MerchelloStripePaymentAdapter" },
  { name: "stripe-card-elements-adapter", globalName: "MerchelloStripeCardElementsAdapter" },
  { name: "stripe-express-adapter", globalName: "MerchelloStripeExpressAdapter" },
  { name: "worldpay-payment-adapter", globalName: "MerchelloWorldPayPaymentAdapter" },
  { name: "worldpay-express-adapter", globalName: "MerchelloWorldPayExpressAdapter" },
  { name: "shoppay-payment-adapter", globalName: "MerchelloShopPayPaymentAdapter" },
  { name: "opayo-payment-adapter", globalName: "MerchelloOpayoPaymentAdapter" },
];

for (const adapter of adapters) {
  await build({
    configFile: false,
    root: clientRoot,
    publicDir: false,
    logLevel: "warn",
    resolve: {
      alias: {
        "@checkout": resolve(clientRoot, "src/checkout"),
      },
    },
    define: {
      "process.env.NODE_ENV": JSON.stringify("production"),
    },
    build: {
      lib: {
        entry: resolve(clientRoot, `src/checkout/adapters/${adapter.name}.ts`),
        name: adapter.globalName,
        formats: ["iife"],
        fileName: () => `${adapter.name}.js`,
      },
      outDir: resolve(clientRoot, "../wwwroot/App_Plugins/Merchello/js/checkout/adapters"),
      emptyOutDir: false,
      sourcemap: process.env.MERCHELLO_SOURCEMAPS === "true",
      minify: "esbuild",
      rollupOptions: {
        external: [],
      },
    },
  });
}

console.log(`Built ${adapters.length} checkout payment adapters into wwwroot/App_Plugins/Merchello/js/checkout/adapters/`);
