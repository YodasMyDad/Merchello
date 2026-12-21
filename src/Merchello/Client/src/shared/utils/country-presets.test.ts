import { describe, expect, it } from "vitest";
import {
  COUNTRY_GROUP_PRESETS,
  formatCountryRegionDisplay,
  getMatchingPresetCodes,
} from "@shared/utils/country-presets.js";
import { getPostalCodeLabel } from "@checkout/utils/formatting.js";

describe("country-presets utilities", () => {
  it("contains all 27 EU member states including Bulgaria (BG) and Croatia (HR)", () => {
    const eu = COUNTRY_GROUP_PRESETS.find((p) => p.id === "eu");
    expect(eu).toBeDefined();
    expect(new Set(eu!.codes).size).toBe(27);
    expect(eu!.codes).toContain("BG");
    expect(eu!.codes).toContain("HR");
    expect(eu!.codes).not.toContain("GB");
    expect(eu!.codes).not.toContain("CH");
    expect(eu!.codes).not.toContain("NO");
  });

  it("includes UK and Crown Dependencies in UK & Islands preset", () => {
    const uk = COUNTRY_GROUP_PRESETS.find((p) => p.id === "uk-crown");
    expect(uk).toBeDefined();
    expect(uk!.codes).toEqual(["GB", "GG", "JE", "IM"]);
  });

  it("intersects preset codes cleanly with warehouse-allowed countries", () => {
    const eu = COUNTRY_GROUP_PRESETS.find((p) => p.id === "eu")!;
    const allowed = new Set(["GB", "DE", "FR", "BG", "HR", "US"]);
    expect(getMatchingPresetCodes(eu, allowed)).toEqual(["BG", "DE", "FR", "HR"]);
  });

  it("formats wildcard, country-only, country+region, and fallback displays cleanly", () => {
    const countryMap = new Map<string, string>([
      ["GB", "United Kingdom"],
      ["US", "United States"],
    ]);

    expect(formatCountryRegionDisplay("*", null, countryMap, "Worldwide (All Countries)")).toBe(
      "Worldwide (All Countries)",
    );
    expect(formatCountryRegionDisplay("gb", null, countryMap, "Worldwide")).toBe("United Kingdom (GB)");
    expect(formatCountryRegionDisplay("US", "ca", countryMap, "Worldwide")).toBe("CA, United States (US)");
    expect(formatCountryRegionDisplay("ZZ", null, countryMap, "Worldwide", "Custom Label")).toBe("Custom Label");
    expect(formatCountryRegionDisplay("ZZ", "01", countryMap, "Worldwide")).toBe("01, ZZ");
  });

  it("uses Postcode label for GB and Crown Dependencies GG/JE/IM in checkout", () => {
    expect(getPostalCodeLabel("GB")).toBe("Postcode");
    expect(getPostalCodeLabel("GG")).toBe("Postcode");
    expect(getPostalCodeLabel("JE")).toBe("Postcode");
    expect(getPostalCodeLabel("IM")).toBe("Postcode");
    expect(getPostalCodeLabel("US")).toBe("ZIP code");
  });
});
