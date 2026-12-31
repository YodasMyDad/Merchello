import type { CheckoutLineItemDto } from "../types/checkout.types.js";

type TranslateFn = (key: string, fallback: string, ...args: Array<string | number>) => string;

/**
 * What a renewal charges, and what to say about its delivery. The full amount is known once a delivery option is chosen.
 * A payment provider can have its own price for the plan, so the text follows the payment method that is selected.
 */
export function describeCheckoutRenewal(
  line: CheckoutLineItemDto,
  t: TranslateFn,
  providerAlias?: string | null,
): { amount: string; shippingNote: string | null } {
  const productAmount =
    line.formattedDisplayRecurringLineTotal || line.formattedDisplayLineTotal || line.formattedLineTotal;
  const alias = providerAlias?.toLowerCase();
  if (alias && line.renewalPlanPriceProviders?.some((provider) => provider.toLowerCase() === alias)) {
    return { amount: productAmount, shippingNote: null };
  }

  const amount = line.formattedRenewalTotal || productAmount;

  if (line.renewalShipping === "Free") {
    return { amount, shippingNote: t("checkout.renewalFreeShipping", "Free shipping on renewals") };
  }

  if (line.formattedRenewalShipping) {
    return {
      amount,
      shippingNote: t("checkout.renewalIncludesShipping", "Includes {0} shipping", line.formattedRenewalShipping),
    };
  }

  return {
    amount,
    shippingNote:
      line.renewalShipping === "Charged" && !line.formattedRenewalTotal
        ? t("checkout.renewalPlusShipping", "Plus shipping on each renewal")
        : null,
  };
}
