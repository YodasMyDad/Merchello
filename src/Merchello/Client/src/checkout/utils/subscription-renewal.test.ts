import { describe, expect, it } from "vitest";
import type { CheckoutLineItemDto } from "../types/checkout.types.js";
import { describeCheckoutRenewal } from "./subscription-renewal.js";

const translate = (_key: string, fallback: string, ...args: Array<string | number>): string =>
  fallback.replace("{0}", String(args[0] ?? ""));

function describeLine(line: Partial<CheckoutLineItemDto>): { amount: string; shippingNote: string | null } {
  return describeCheckoutRenewal({ formattedDisplayLineTotal: "£20.00", ...line } as CheckoutLineItemDto, translate);
}

describe("describeCheckoutRenewal", () => {
  it("shows the full amount with its delivery", () => {
    expect(
      describeLine({ renewalShipping: "Charged", formattedRenewalTotal: "£24.00", formattedRenewalShipping: "£4.00" }),
    ).toEqual({ amount: "£24.00", shippingNote: "Includes £4.00 shipping" });
  });

  it("says that delivery comes on top while its price is not known", () => {
    expect(describeLine({ renewalShipping: "Charged" })).toEqual({
      amount: "£20.00",
      shippingNote: "Plus shipping on each renewal",
    });
  });

  it("says that delivery is free", () => {
    expect(describeLine({ renewalShipping: "Free", formattedRenewalTotal: "£20.00" })).toEqual({
      amount: "£20.00",
      shippingNote: "Free shipping on renewals",
    });
  });

  it("says nothing about delivery for a digital product or a price that is managed at the provider", () => {
    expect(describeLine({}).shippingNote).toBeNull();
    expect(describeLine({ renewalShipping: "InPlanPrice", formattedRenewalTotal: "£20.00" }).shippingNote).toBeNull();
  });

  it("follows the chosen payment method when only one provider has its own price for the plan", () => {
    const line = {
      formattedDisplayLineTotal: "£20.00",
      renewalShipping: "Charged",
      formattedRenewalTotal: "£24.00",
      formattedRenewalShipping: "£4.00",
      renewalPlanPriceProviders: ["stripe"],
    } as CheckoutLineItemDto;

    expect(describeCheckoutRenewal(line, translate, "Stripe")).toEqual({ amount: "£20.00", shippingNote: null });
    for (const alias of ["paypal", null]) {
      expect(describeCheckoutRenewal(line, translate, alias)).toEqual({
        amount: "£24.00",
        shippingNote: "Includes £4.00 shipping",
      });
    }
  });
});
