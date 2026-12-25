import { describe, expect, it } from "vitest";
import type { PaymentDto, PaymentStatusDto } from "@orders/types/order.types.js";
import { getSuggestedCaptureAmount, isWholeCapture } from "@orders/utils/capture-amount.utils.js";

const payment = (changes: Partial<PaymentDto> = {}): PaymentDto =>
  ({ amount: 100, authorizedAmount: 100, currencyCode: "GBP", ...changes }) as PaymentDto;
const status = (changes: Partial<PaymentStatusDto> = {}): PaymentStatusDto =>
  ({ balanceDue: 100, totalRefunded: 0, currencyCode: "GBP", ...changes }) as PaymentStatusDto;

describe("capture amounts", () => {
  it("suggests what was authorised, but no more than the order owes", () => {
    expect(getSuggestedCaptureAmount(payment(), status())).toBe(100);
    expect(getSuggestedCaptureAmount(payment(), status({ balanceDue: 60 }))).toBe(60);
    expect(getSuggestedCaptureAmount(payment(), status({ balanceDue: 140 }))).toBe(100);
    expect(getSuggestedCaptureAmount(payment(), null)).toBe(100);
  });

  it("does not compare amounts in two currencies", () => {
    expect(getSuggestedCaptureAmount(payment({ currencyCode: "USD" }), status({ balanceDue: 60 }))).toBe(100);
  });

  it("lets the backend work out a whole capture only when the order owes all of it", () => {
    expect(isWholeCapture(100, payment(), status())).toBe(true);
    expect(isWholeCapture(99.99, payment(), status())).toBe(false);
    expect(isWholeCapture(100, payment(), status({ balanceDue: 60 }))).toBe(false);
    expect(isWholeCapture(100, payment(), status({ totalRefunded: 5 }))).toBe(false);
  });
});
