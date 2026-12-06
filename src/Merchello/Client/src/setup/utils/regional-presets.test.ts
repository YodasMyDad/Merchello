import { describe, expect, it } from "vitest";
import { getRegionalStorePreset } from "@setup/utils/regional-presets.js";

describe("regional store presets", () => {
  it("returns UK VAT preset with tax-inclusive GBP pricing for GB", () => {
    const preset = getRegionalStorePreset("gb");

    expect(preset.currencyCode).toBe("GBP");
    expect(preset.displayPricesIncTax).toBe(true);
    expect(preset.taxGroupName).toBe("UK VAT");
    expect(preset.taxRate).toBe(20);
    expect(preset.isShippingTaxable).toBe(true);
  });

  it("returns US sales tax preset with tax-exclusive USD pricing for US", () => {
    const preset = getRegionalStorePreset(" US ");

    expect(preset.currencyCode).toBe("USD");
    expect(preset.displayPricesIncTax).toBe(false);
    expect(preset.taxRate).toBe(0);
    expect(preset.isShippingTaxable).toBe(false);
  });

  it("returns GST/VAT presets for AU and DE", () => {
    const au = getRegionalStorePreset("AU");
    const de = getRegionalStorePreset("DE");

    expect(au.currencyCode).toBe("AUD");
    expect(au.taxRate).toBe(10);
    expect(au.displayPricesIncTax).toBe(true);

    expect(de.currencyCode).toBe("EUR");
    expect(de.taxRate).toBe(19);
    expect(de.displayPricesIncTax).toBe(true);
  });

  it("falls back safely for unknown or empty country codes", () => {
    const fallbackUnknown = getRegionalStorePreset("ZZ");
    const fallbackNull = getRegionalStorePreset(null);

    expect(fallbackUnknown.currencyCode).toBe("USD");
    expect(fallbackUnknown.taxRate).toBe(0);
    expect(fallbackNull).toEqual(fallbackUnknown);
  });
});
