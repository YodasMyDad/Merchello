import { describe, expect, it } from "vitest";
import { getDiscountDisplay } from "@orders/utils/discount-preview.utils.js";
import { DiscountValueType } from "@orders/types/order.types.js";
import type { DiscountLineItemDto, DiscountPreviewDto, PreviewEditResultDto } from "@orders/types/order.types.js";

const discount: DiscountLineItemDto = {
  id: "d1",
  name: "Ten percent",
  amount: 12,
  type: DiscountValueType.FixedAmount,
  value: 12,
  reason: null,
  isVisibleToCustomer: true,
};
const show = (discounts?: DiscountPreviewDto[] | null, isCalculating = false, hasFailed = false) =>
  getDiscountDisplay({
    discount,
    preview: discounts === null ? null : ({ discounts } as PreviewEditResultDto),
    isCalculating,
    hasFailed,
  });

describe("discount preview", () => {
  it("shows what the server calculated for this discount", () => {
    const other = { id: "d2", amount: 3, value: 3, shownAmount: 3, shownValue: 3, isRemoved: false };
    expect(show([other, { id: "d1", amount: 6, value: 6, shownAmount: 6, shownValue: 6, isRemoved: false }])).toEqual({ state: "known", amount: 6, value: 6 });
  });

  it("shows the amount that adds up with the shown prices when tax was taken off", () => {
    const withoutTax = { id: "d1", amount: 12, value: 12, shownAmount: 10, shownValue: 10, isRemoved: false };
    expect(show([withoutTax])).toEqual({ state: "known", amount: 10, value: 10 });
  });

  it("says that the discount will be removed", () => {
    expect(show([{ id: "d1", amount: 0, value: 0, shownAmount: 0, shownValue: 0, isRemoved: true }]).state).toBe("removed");
  });

  it("does not present an old amount while a new preview is loading or after it failed", () => {
    const previous = [{ id: "d1", amount: 6, value: 6, shownAmount: 6, shownValue: 6, isRemoved: false }];
    expect(show(previous, true).state).toBe("calculating");
    expect(show(null, false, true).state).toBe("unknown");
  });

  it("shows the stored amount when the server sends no list", () => {
    expect(show(undefined)).toEqual({ state: "known", amount: 12, value: 12 });
  });
});
