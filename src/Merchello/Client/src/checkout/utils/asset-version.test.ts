import { describe, expect, it } from "vitest";
import { withAssetVersion } from "./asset-version.js";

const ADAPTER = "/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js";
const CHECKOUT = "https://shop.example/App_Plugins/Merchello/js/checkout/checkout-app.js";

describe("withAssetVersion", () => {
  it("gives scripts of the package the version of the checkout", () => {
    expect(withAssetVersion(ADAPTER, `${CHECKOUT}?v=2.15.0.0`)).toBe(`${ADAPTER}?v=2.15.0.0`);
    expect(withAssetVersion(ADAPTER.toLowerCase(), `${CHECKOUT}?v=a b`)).toBe(`${ADAPTER.toLowerCase()}?v=a%20b`);
  });

  it("leaves every other URL as it is", () => {
    for (const url of [
      `${ADAPTER}?v=1`,
      "https://www.paypal.com/sdk/js?client-id=x",
      "https://js.stripe.com/v3/",
      "/App_Plugins/MyGateway/adapter.js",
      `https://cdn.example${ADAPTER}`,
    ]) {
      expect(withAssetVersion(url, `${CHECKOUT}?v=2.15.0.0`)).toBe(url);
    }
  });

  it("adds nothing when a custom layout loads the checkout without a version", () => {
    expect(withAssetVersion(ADAPTER, CHECKOUT)).toBe(ADAPTER);
  });
});
