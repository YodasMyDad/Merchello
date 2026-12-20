import { describe, it, expect } from "vitest";
import {
  getSafeProviderScriptUrl,
  hasProviderConnectionTargetChanged,
  isCreatingProviderStoreOverride,
  isMaskedProviderSecret,
  MASKED_PROVIDER_SECRET,
} from "@shared/utils/provider-secret.js";

describe("provider-secret", () => {
  it("recognizes the backend masked secret sentinel", () => {
    expect(MASKED_PROVIDER_SECRET).toBe("********");
    expect(isMaskedProviderSecret("********")).toBe(true);
  });

  it("returns false for real secrets, partial masks, and empty values", () => {
    expect(isMaskedProviderSecret("sk_live_12345")).toBe(false);
    expect(isMaskedProviderSecret("*******")).toBe(false);
    expect(isMaskedProviderSecret("*********")).toBe(false);
    expect(isMaskedProviderSecret("")).toBe(false);
    expect(isMaskedProviderSecret(null)).toBe(false);
    expect(isMaskedProviderSecret(undefined)).toBe(false);
  });

  it("detects when creating a store override from an inherited global provider", () => {
    expect(isCreatingProviderStoreOverride({ inheritsGlobal: true, isStoreOverride: false })).toBe(true);
    expect(isCreatingProviderStoreOverride({ inheritsGlobal: true, isStoreOverride: true })).toBe(false);
    expect(isCreatingProviderStoreOverride({ inheritsGlobal: false, isStoreOverride: false })).toBe(false);
    expect(isCreatingProviderStoreOverride(undefined)).toBe(false);
  });

  it("detects connection target host or URL changes accurately", () => {
    const fields = [
      { key: "apiBaseUrl", fieldType: "Url" },
      { key: "shopDomain", fieldType: "Text" },
      { key: "merchantName", fieldType: "Text" },
    ];
    expect(
      hasProviderConnectionTargetChanged(
        fields,
        { apiBaseUrl: "https://api.example.com/", shopDomain: "store.myshopify.com", merchantName: "A" },
        { apiBaseUrl: "https://API.EXAMPLE.COM", shopDomain: "STORE.MYSHOPIFY.COM/", merchantName: "B" },
      ),
    ).toBe(false);
    expect(
      hasProviderConnectionTargetChanged(
        fields,
        { apiBaseUrl: "https://api.example.com", shopDomain: "store.myshopify.com" },
        { apiBaseUrl: "https://evil.example.net", shopDomain: "store.myshopify.com" },
      ),
    ).toBe(true);
  });

  it("validates provider script URLs and blocks javascript/data/protocol-relative/http-on-https URLs", () => {
    expect(getSafeProviderScriptUrl("https://js.stripe.com/v3/")).toBe("https://js.stripe.com/v3/");
    expect(
      getSafeProviderScriptUrl("/App_Plugins/Merchello/js/checkout/adapters/stripe-adapter.js", {
        allowAppPluginsRelative: true,
      }),
    ).toBe("/App_Plugins/Merchello/js/checkout/adapters/stripe-adapter.js");
    expect(
      getSafeProviderScriptUrl("/App_Plugins/Merchello/js/checkout/adapters/stripe-adapter.js", {
        allowAppPluginsRelative: false,
      }),
    ).toBeNull();
    expect(getSafeProviderScriptUrl("javascript:alert(1)")).toBeNull();
    expect(getSafeProviderScriptUrl("data:text/javascript,alert(1)")).toBeNull();
    expect(getSafeProviderScriptUrl("//evil.example/a.js", { allowAppPluginsRelative: true })).toBeNull();
    expect(
      getSafeProviderScriptUrl("/App_Plugins/Merchello/../evil.js", { allowAppPluginsRelative: true }),
    ).toBeNull();
    expect(
      getSafeProviderScriptUrl("http://insecure.example/sdk.js", { currentProtocol: "https:" }),
    ).toBeNull();
  });
});
