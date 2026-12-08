import { describe, it, expect } from "vitest";
import { isMaskedProviderSecret, MASKED_PROVIDER_SECRET } from "@shared/utils/provider-secret.js";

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
});
