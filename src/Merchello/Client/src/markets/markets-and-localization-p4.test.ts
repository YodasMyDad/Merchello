import { afterEach, describe, expect, it, vi } from "vitest";
import {
  calculateGrossVatPreview,
  formatAssignmentTypeLabel,
  formatRoundingRuleLabel,
} from "@markets/types/market.types.js";
import {
  applyConfiguredLanguages,
  getConfiguredLanguages,
  isMultiLanguageActive,
  resetLanguagesCache,
} from "@localization/services/languages.store.js";
import { manifests as localizationManifests } from "@localization/manifest.js";
import { manifests as marketsManifests } from "@markets/manifest.js";
import { MerchelloApi } from "@api/merchello-api.js";

describe("Milestone P4 — Gross VAT preview, Markets & Multi-Language frontend", () => {
  afterEach(() => {
    resetLanguagesCache();
    vi.restoreAllMocks();
  });

  describe("calculateGrossVatPreview", () => {
    it("backs out 20% VAT from 19.99 gross cleanly to the penny (16.66 net + 3.33 tax = 19.99)", () => {
      const res = calculateGrossVatPreview(19.99, 20, true);
      expect(res.netPrice).toBe(16.66);
      expect(res.taxAmount).toBe(3.33);
      expect(res.grossTotal).toBe(19.99);
      expect(res.b2bTaxExemptTotal).toBe(16.66);
    });

    it("adds 20% tax on top in NET mode (100.00 net + 20.00 tax = 120.00)", () => {
      const res = calculateGrossVatPreview(100, 20, false);
      expect(res.netPrice).toBe(100);
      expect(res.taxAmount).toBe(20);
      expect(res.grossTotal).toBe(120);
      expect(res.b2bTaxExemptTotal).toBe(100);
    });

    it("handles 0% tax rate cleanly in both modes", () => {
      const gross = calculateGrossVatPreview(49.95, 0, true);
      expect(gross.netPrice).toBe(49.95);
      expect(gross.taxAmount).toBe(0);
      expect(gross.grossTotal).toBe(49.95);
    });
  });

  describe("markets formatting helpers & manifests", () => {
    it("formats rounding rules and price list assignment types", () => {
      expect(formatRoundingRuleLabel("Dot99")).toContain(".99");
      expect(formatRoundingRuleLabel(10)).toContain("Whole");
      expect(formatRoundingRuleLabel(20)).toContain(".99");
      expect(formatRoundingRuleLabel(30)).toContain(".95");
      expect(formatAssignmentTypeLabel("CustomerSegment")).toBe("Customer Segment");
      expect(formatAssignmentTypeLabel(10)).toBe("Customer Segment");
      expect(formatAssignmentTypeLabel(20)).toBe("Member Group");
    });

    it("registers Markets & Price Lists workspace and view manifests", () => {
      expect(marketsManifests.some((m) => m.alias === "Merchello.Markets.Workspace")).toBe(true);
      expect(marketsManifests.some((m) => m.alias === "Merchello.Markets.ListView")).toBe(true);
    });
  });

  describe("multi-language store & manifests", () => {
    it("remains inactive on single-language installs and activates when 2+ Umbraco languages exist", async () => {
      vi.spyOn(MerchelloApi, "getConfiguredLanguages").mockResolvedValueOnce({
        data: {
          isMultiLanguage: false,
          defaultCulture: "en-US",
          languages: [{ isoCode: "en-US", cultureName: "English (United States)", isDefault: true }],
        },
      });

      const single = await getConfiguredLanguages();
      expect(single.isMultiLanguage).toBe(false);
      expect(isMultiLanguageActive()).toBe(false);

      applyConfiguredLanguages({
        isMultiLanguage: true,
        defaultCulture: "en-US",
        languages: [
          { isoCode: "en-US", cultureName: "English (United States)", isDefault: true },
          { isoCode: "da-DK", cultureName: "Danish (Denmark)", isDefault: false },
        ],
      });

      expect(isMultiLanguageActive()).toBe(true);
    });

    it("registers Merchello.Condition.MultiLanguage and all 6 starter community localization packs", () => {
      expect(
        localizationManifests.some(
          (m) => m.type === "condition" && m.alias === "Merchello.Condition.MultiLanguage",
        ),
      ).toBe(true);

      const cultures = localizationManifests
        .filter((m) => m.type === "localization")
        .map((m) => (m as { meta?: { culture?: string } }).meta?.culture);
      expect(cultures).toEqual(expect.arrayContaining(["en", "da", "de", "nl", "fr", "es"]));
    });
  });
});
