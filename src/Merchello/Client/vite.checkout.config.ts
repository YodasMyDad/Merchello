import { defineConfig } from "vite";
import { resolve } from "path";

export default defineConfig({
  publicDir: false,
  resolve: {
    alias: {
      "@checkout": resolve(__dirname, "src/checkout"),
    },
  },
  define: {
    "process.env.NODE_ENV": JSON.stringify("production"),
  },
  build: {
    lib: {
      entry: resolve(__dirname, "src/checkout/entry.ts"),
      formats: ["es"],
      fileName: () => "checkout-app.js",
    },
    outDir: "../wwwroot/App_Plugins/Merchello/js/checkout",
    emptyOutDir: false,
    sourcemap: process.env.MERCHELLO_SOURCEMAPS === "true",
    minify: "esbuild",
    rollupOptions: {
      // Self-contained bundle: bundles Lit + DOMPurify, zero @umbraco/* or CDN dependencies.
      external: [],
    },
  },
});
