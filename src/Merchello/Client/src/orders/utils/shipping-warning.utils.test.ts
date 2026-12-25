import { describe, expect, it } from "vitest";
import { InvoicePaymentStatus } from "@orders/types/order.types.js";
import { getShippingWarningState } from "@orders/utils/shipping-warning.utils.js";

describe("getShippingWarningState", () => {
  it.each([
    ["paid", InvoicePaymentStatus.Paid, 0, false, false, false, false],
    ["part refunded, nothing due", InvoicePaymentStatus.PartiallyRefunded, 0, true, false, false, false],
    ["part refunded, an item added", InvoicePaymentStatus.PartiallyRefunded, 60, true, false, true, false],
    ["unpaid", InvoicePaymentStatus.Unpaid, 180, true, false, true, false],
    ["refunded in full", InvoicePaymentStatus.Refunded, 0, false, false, false, true],
    ["refunded in full, an item added", InvoicePaymentStatus.Refunded, 60, false, false, false, true],
    ["money that was never matched went back", InvoicePaymentStatus.Refunded, 180, true, false, true, false],
    ["cancelled and refunded", InvoicePaymentStatus.Refunded, 0, false, true, false, false],
    ["cancelled and unpaid", InvoicePaymentStatus.Unpaid, 180, false, true, false, false],
  ])("%s", (_name, paymentStatus, balanceDue, canRecordPayment, isCancelled, hasOutstandingBalance, isRefundedInFull) => {
    expect(getShippingWarningState({ paymentStatus, balanceDue, canRecordPayment, isCancelled })).toEqual({ hasOutstandingBalance, isRefundedInFull });
  });

  it("warns about nothing while no order is loaded", () => {
    expect(getShippingWarningState(undefined)).toEqual({ hasOutstandingBalance: false, isRefundedInFull: false });
  });
});
