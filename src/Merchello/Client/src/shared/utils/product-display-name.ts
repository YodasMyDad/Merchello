/**
 * The name of a product and its variant on one line, such as "Classic Backpack — Black - S".
 * Same rules as `ProductDisplayName.Combine` on the server.
 */
export function getProductDisplayName(rootName?: string | null, variantName?: string | null): string {
  const root = rootName?.trim() ?? "";
  const variant = variantName?.trim() ?? "";
  if (!root || !variant) return root || variant;

  const lowerRoot = root.toLowerCase();
  const lowerVariant = variant.toLowerCase();
  return lowerVariant === lowerRoot || lowerVariant.startsWith(`${lowerRoot} `) ? variant : `${root} — ${variant}`;
}
