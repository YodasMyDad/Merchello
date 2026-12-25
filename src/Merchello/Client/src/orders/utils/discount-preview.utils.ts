import type { DiscountLineItemDto, PreviewEditResultDto } from "@orders/types/order.types.js";

export type DiscountDisplayState = "known" | "calculating" | "unknown" | "removed";

export interface DiscountDisplay {
  state: DiscountDisplayState;
  /** The calculated amount. Only right when the state is "known". */
  amount: number;
  /** The percentage or fixed amount. Only right when the state is "known". */
  value: number;
}

export interface DiscountDisplayInput {
  discount: DiscountLineItemDto;
  preview: PreviewEditResultDto | null;
  isCalculating: boolean;
  hasFailed: boolean;
}

/**
 * What to show for a discount that is already on the order while the order is edited. The amounts come from the server's
 * preview. Without a preview for the current changes, the stored amount may be wrong, so it is not "known".
 */
export function getDiscountDisplay({ discount, preview, isCalculating, hasFailed }: DiscountDisplayInput): DiscountDisplay {
  const stored = { amount: discount.amount, value: discount.value };
  if (isCalculating) return { state: "calculating", ...stored };
  if (hasFailed) return { state: "unknown", ...stored };

  // An older server does not send the list
  const previewed = preview?.discounts?.find((d) => d.id === discount.id);
  if (!previewed) return { state: "known", ...stored };
  return { state: previewed.isRemoved ? "removed" : "known", amount: previewed.shownAmount, value: previewed.shownValue };
}
