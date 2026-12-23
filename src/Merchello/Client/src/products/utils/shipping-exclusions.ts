import { MerchelloApi } from "@api/merchello-api.js";

/** Shipping options the user ticked (excluded) or unticked (allowed), by option ID. */
export type ShippingExclusionChanges = ReadonlyMap<string, boolean>;

/**
 * Saves only the options the user toggled, so exclusions of other options are kept. The server changes all variants
 * together or none. Pass a variant ID to change that variant only.
 */
export async function saveShippingExclusionChanges(
  productRootId: string,
  changes: ShippingExclusionChanges,
  variantId?: string,
): Promise<Error | null> {
  if (changes.size === 0) return null;

  const idsWhere = (isExcluded: boolean): string[] =>
    [...changes].filter(([, value]) => value === isExcluded).map(([id]) => id);
  const { error } = await MerchelloApi.changeShippingExclusions(productRootId, {
    ...(variantId ? { variantId } : {}),
    excludeShippingOptionIds: idsWhere(true),
    allowShippingOptionIds: idsWhere(false),
  });
  return error ?? null;
}
