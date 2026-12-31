import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("./utils/asset-version.js", () => ({ withAssetVersion: (src: string): string => `${src}?v=test` }));
import { PaymentHost } from "./engine/payment-host.js";

describe("scripts of the package", () => {
  afterEach(() => { document.head.innerHTML = ""; });

  it("PaymentHost loads an adapter with the version", () => {
    const host = new PaymentHost({} as never);
    void host.loadScript("/App_Plugins/Merchello/js/checkout/adapters/opayo-payment-adapter.js").catch(() => undefined);
    expect(document.querySelector("script")?.getAttribute("src")).toMatch(/\?v=test$/);
  });

  it("the express buttons do too", () => {
    const source = readFileSync(join(__dirname, "components/merchello-express-checkout.ts"), "utf8");
    expect(source).toContain("loadScript(withAssetVersion(url))");
  });
});
