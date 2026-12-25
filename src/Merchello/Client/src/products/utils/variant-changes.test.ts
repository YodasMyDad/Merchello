import { describe, expect, it } from "vitest";
import type { ProductOptionDto } from "@products/types/product.types.js";
import { getVariantChanges } from "@products/utils/variant-changes.js";

const option = (id: string, valueIds: string[], isVariant = true): ProductOptionDto =>
  ({ id, name: id, isVariant, values: valueIds.map((v) => ({ id: v, name: v })) }) as ProductOptionDto;

const size = option("size", ["s", "m", "l"]);
const colour = option("colour", ["red", "blue"]);

describe("getVariantChanges", () => {
  it.each([
    ["an added value", [size], [option("size", ["s", "m", "l", "xl"])], 3, { keptCount: 3, removedCount: 0, addedCount: 1 }],
    ["a removed value", [size], [option("size", ["s", "m"])], 3, { keptCount: 2, removedCount: 1, addedCount: 0 }],
    ["an added option", [size], [size, colour], 3, { keptCount: 3, removedCount: 0, addedCount: 3 }],
    ["a removed option", [size, colour], [size], 6, { keptCount: 3, removedCount: 3, addedCount: 0 }],
    ["the last option removed", [size], [], 3, { keptCount: 1, removedCount: 2, addedCount: 0 }],
    ["the first option", [], [size], 1, { keptCount: 1, removedCount: 0, addedCount: 2 }],
    ["an option that no longer makes variants", [size, colour], [size, option("colour", ["red", "blue"], false)], 6, { keptCount: 3, removedCount: 3, addedCount: 0 }],
    ["an added add-on", [size], [size, option("gift", ["wrap"], false)], 3, { keptCount: 3, removedCount: 0, addedCount: 0 }],
  ])("%s", (_name, original, current, count, expected) => {
    expect(getVariantChanges(original, current, count)).toEqual(expected);
  });
});
