import { build } from "vite";
import { resolve, dirname } from "path";
import { fileURLToPath } from "url";

const __filename = fileURLToPath(import.meta.url);
const __dirname = dirname(__filename);
const clientRoot = resolve(__dirname, "..");

const widgets = [
  { entry: "src/storefront-widgets/account-portal.element.ts", fileName: "account-portal.js" },
  { entry: "src/storefront-widgets/mini-cart.element.ts", fileName: "mini-cart.js" },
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
      sourcemap: true,
      minify: "esbuild",
      rollupOptions: {
        external: [],
      },
    },
  });
}

console.log(`Built ${widgets.length} drop-in storefront web components into wwwroot/App_Plugins/Merchello/js/storefront/`);
