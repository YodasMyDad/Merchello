import type { ProductOptionDto } from "@products/types/product.types.js";

export interface VariantChanges {
  removedCount: number;
  addedCount: number;
  /** Variants that keep their price, stock, images and SKU. */
  keptCount: number;
}

const countCombinations = (valueCounts: number[]): number => valueCounts.reduce((total, count) => total * count, 1);

/**
 * What saving the edited options does to the variants, to tell the user before it happens. The server keeps one variant
 * for each combination of the option values that stay: an added option makes new variants next to it, a removed option
 * makes several variants equal, and one of them goes on.
 */
export function getVariantChanges(
  original: ProductOptionDto[],
  current: ProductOptionDto[],
  currentVariantCount: number,
): VariantChanges {
  const before = original.filter((option) => option.isVariant);
  const after = current.filter((option) => option.isVariant);

  const keptValueCounts = after.flatMap((option) => {
    const previous = before.find((o) => o.id === option.id);
    return previous ? [option.values.filter((value) => previous.values.some((v) => v.id === value.id)).length] : [];
  });
  const newTotal = after.length > 0 ? countCombinations(after.map((option) => option.values.length || 1)) : 1;
  const keptCount = Math.min(currentVariantCount, newTotal, countCombinations(keptValueCounts));

  return { keptCount, removedCount: currentVariantCount - keptCount, addedCount: newTotal - keptCount };
}
