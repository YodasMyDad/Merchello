import { describe, expect, it } from "vitest";
import {
  COLLECTION_RULE_FIELDS,
  COLLECTION_SORT_ORDERS,
  createDefaultCollectionRule,
  generateCollectionSlugPreview,
  getCollectionSortOrderKey,
  getDefaultValueForField,
  getRuleFieldKey,
  getRuleOperatorKey,
  getSupportedOperatorsForField,
  isBooleanRuleField,
  isNumericRuleField,
} from "@collections/utils/collection-rules.utils.js";

describe("collection-rules.utils", () => {
  it("returns valid operators and default values for all 9 rule fields", () => {
    expect(COLLECTION_RULE_FIELDS).toHaveLength(9);
    for (const field of COLLECTION_RULE_FIELDS) {
      const ops = getSupportedOperatorsForField(field);
      expect(ops.length).toBeGreaterThan(0);

      const rule = createDefaultCollectionRule(field);
      expect(rule.field).toBe(field);
      expect(ops).toContain(rule.operator);
      expect(getRuleFieldKey(field).key).toMatch(/^merchelloCollections_ruleField/);
      for (const op of ops) {
        expect(getRuleOperatorKey(field, op).key).toMatch(/^merchelloCollections_ruleOp/);
      }
    }

    expect(isBooleanRuleField("OnSale")).toBe(true);
    expect(isBooleanRuleField("InStock")).toBe(true);
    expect(isBooleanRuleField("Price")).toBe(false);

    expect(isNumericRuleField("Price")).toBe(true);
    expect(isNumericRuleField("CompareAtPrice")).toBe(true);
    expect(isNumericRuleField("Title")).toBe(false);

    expect(getDefaultValueForField("OnSale")).toBe("true");
    expect(getDefaultValueForField("InStock")).toBe("true");
    expect(getDefaultValueForField("DateCreated")).toBe("30d");
    expect(getDefaultValueForField("Tag")).toBe("");
  });

  it("maps every sort order to a localization key", () => {
    expect(COLLECTION_SORT_ORDERS).toHaveLength(8);
    for (const order of COLLECTION_SORT_ORDERS) {
      expect(getCollectionSortOrderKey(order).key).toMatch(/^merchelloCollections_sort/);
    }
  });

  it("generates clean URL slug previews", () => {
    expect(generateCollectionSlugPreview("  Summer Sale 2026!  ")).toBe("summer-sale-2026");
    expect(generateCollectionSlugPreview("Men's & Women's — Coats")).toBe("mens-womens-coats");
    expect(generateCollectionSlugPreview("")).toBe("");
  });
});
