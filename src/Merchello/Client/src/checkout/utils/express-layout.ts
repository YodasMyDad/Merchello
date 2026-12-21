import type { ExpressCheckoutLayout, ExpressCheckoutMethodDto } from "../types/checkout.types.js";

/**
 * Normalizes a server- or window-supplied Express Checkout layout setting.
 */
export function normalizeExpressCheckoutLayout(value?: string | null): ExpressCheckoutLayout {
  const normalized = (value ?? "").trim().toLowerCase();
  if (normalized === "singlecolumn" || normalized === "single-column" || normalized === "single") {
    return "SingleColumn";
  }
  if (normalized === "twocolumns" || normalized === "two-columns" || normalized === "two") {
    return "TwoColumns";
  }
  return "Auto";
}

/**
 * Counts how many distinct visible wrapper slots the configured express methods are expected to occupy.
 * Stripe consolidates Apple Pay, Google Pay, and Link into a single Express Checkout Element wrapper.
 */
export function getEffectiveExpressWrapperCount(methods: readonly ExpressCheckoutMethodDto[]): number {
  let count = 0;
  let hasStripe = false;

  for (const method of methods) {
    const provider = (method.providerAlias ?? "").trim().toLowerCase();
    if (provider === "stripe") {
      if (!hasStripe) {
        hasStripe = true;
        count += 1;
      }
      continue;
    }
    count += 1;
  }

  return count;
}

/**
 * Returns true if any configured express method belongs to a provider other than `excludedProviderAlias`.
 */
export function hasOtherExpressProviders(
  methods: readonly ExpressCheckoutMethodDto[],
  excludedProviderAlias: string,
): boolean {
  const excluded = excludedProviderAlias.trim().toLowerCase();
  return methods.some((method) => (method.providerAlias ?? "").trim().toLowerCase() !== excluded);
}

/**
 * Determines whether the Express Checkout container should render 2 columns on `sm+` viewports.
 * Always collapses to 1 full-width column when only 0 or 1 wrapper is visible, or when `SingleColumn` is configured.
 */
export function resolveExpressContainerUsesTwoColumns(
  layout: ExpressCheckoutLayout,
  wrapperCount: number,
): boolean {
  return layout !== "SingleColumn" && wrapperCount >= 2;
}

/**
 * Under `Auto` layout with an odd count of 3+ visible wrappers in a 2-column grid,
 * spans the trailing wrapper full width (`sm:col-span-2`) to avoid a half-width orphan row.
 */
export function shouldSpanOddLastExpressWrapper(
  layout: ExpressCheckoutLayout,
  visibleWrapperCount: number,
): boolean {
  return layout === "Auto" && visibleWrapperCount >= 3 && visibleWrapperCount % 2 === 1;
}

/**
 * Resolves Stripe's internal `expressCheckout` Element `layout.maxColumns` setting.
 * - `SingleColumn` or sharing the row with another active express provider -> `1`
 * - Sole active express provider under `TwoColumns` -> `2`
 * - Sole active express provider under `Auto` -> `3` (allows Apple Pay / Google Pay / Link to sit side-by-side;
 *   1 available wallet automatically fills 100% width and 2 fill 50% each)
 */
export function resolveStripeExpressMaxColumns(
  layout: ExpressCheckoutLayout | string | null | undefined,
  hasOtherActiveProviders: boolean,
): number {
  const normalized = normalizeExpressCheckoutLayout(layout);
  if (normalized === "SingleColumn" || hasOtherActiveProviders) {
    return 1;
  }
  return normalized === "TwoColumns" ? 2 : 3;
}

/**
 * Checks whether an `.express-button-wrapper` element is currently visible in the layout.
 */
export function isExpressWrapperVisible(wrapper: HTMLElement): boolean {
  if (!wrapper.isConnected) return false;
  if (wrapper.hidden) return false;
  if (wrapper.style.display === "none") return false;
  if (wrapper.classList.contains("hidden")) return false;
  return true;
}
