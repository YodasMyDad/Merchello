import { InvoicePaymentStatus, type OrderDetailDto } from "@orders/types/order.types.js";

export interface ShippingWarningState {
  hasOutstandingBalance: boolean;
  isRefundedInFull: boolean;
}

/**
 * What staff must know before they ship or edit an order. An order that was refunded in full takes no payment any more, so
 * an item that is added later cannot be charged on it. When money that was never matched to the order went back, the server
 * still takes a payment, and then the amount is due.
 */
export function getShippingWarningState(
  order: Pick<OrderDetailDto, "balanceDue" | "paymentStatus" | "canRecordPayment" | "isCancelled"> | null | undefined,
): ShippingWarningState {
  if (!order || order.isCancelled) return { hasOutstandingBalance: false, isRefundedInFull: false };

  const isRefundedInFull = order.paymentStatus === InvoicePaymentStatus.Refunded && !order.canRecordPayment;
  return { hasOutstandingBalance: !isRefundedInFull && order.balanceDue > 0, isRefundedInFull };
}
