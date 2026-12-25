import { describe, expect, it } from "vitest";
import { getProductDisplayName } from "@shared/utils/product-display-name.js";

describe("getProductDisplayName", () => {
  it.each([
    ["Classic Backpack", "Black - S", "Classic Backpack — Black - S"],
    ["Gift Card", "gift card", "gift card"],
    ["Hoodie", "Hoodie Black", "Hoodie Black"],
    ["Hoodie", null, "Hoodie"],
    [null, "Engraving", "Engraving"],
    [undefined, "  ", ""],
  ])("puts %s and %s together", (root, variant, expected) => {
    expect(getProductDisplayName(root, variant)).toBe(expected);
  });
});
