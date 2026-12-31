import type { PaymentDto, PaymentStatusDto } from "@orders/types/order.types.js";

/** The amount to suggest for a capture: what was authorised, but never more than the order still owes. */
export function getSuggestedCaptureAmount(payment: PaymentDto, status: PaymentStatusDto | null): number {
  const authorized = payment.authorizedAmount ?? payment.amount;
  return status && isInOrderCurrency(payment, status) && status.balanceDue > 0
    ? Math.min(authorized, status.balanceDue)
    : authorized;
}

/**
 * Whether staff capture everything that was authorised and the order owes it, so that the backend can work out the amount.
 * After a refund they must send the amount, because the backend does not ask for refunded money again by itself.
 */
export function isWholeCapture(amount: number, payment: PaymentDto, status: PaymentStatusDto | null): boolean {
  const authorized = payment.authorizedAmount ?? payment.amount;
  return Math.abs(amount - authorized) < 0.0001 &&
    (!status || !isInOrderCurrency(payment, status) || (status.balanceDue >= authorized && !status.totalRefunded));
}

function isInOrderCurrency(payment: PaymentDto, status: PaymentStatusDto): boolean {
  return payment.currencyCode?.toUpperCase() === status.currencyCode?.toUpperCase();
}
