import { InvoicePaymentStatus, type OrderDetailDto } from "@orders/types/order.types.js";

export interface ShippingWarningState {
  hasOutstandingBalance: boolean;
  isRefundedInFull: boolean;
}

/**
 * What staff must know before they ship an order. An order that was refunded in full asks for nothing any more, but the
 * customer has their money back.
 */
export function getShippingWarningState(
  order: Pick<OrderDetailDto, "balanceDue" | "paymentStatus" | "isCancelled"> | null | undefined,
): ShippingWarningState {
  const hasOutstandingBalance = !!order && !order.isCancelled && order.balanceDue > 0;
  return {
    hasOutstandingBalance,
    isRefundedInFull: !!order && !order.isCancelled && !hasOutstandingBalance && order.paymentStatus === InvoicePaymentStatus.Refunded,
  };
}
