import type { OrderHoldDto, OrderHoldWarning } from "@orders/types/order.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

/** Explains to staff what put an order on hold. */
export function describeHoldSource(host: object | undefined, hold: OrderHoldDto): string {
  switch (hold.source) {
    case "Staff":
      return localizeTerm(host, "merchelloOrders_holdSourceStaff", "Put on hold by %0%.", hold.placedByName ?? "");
    case "Dispute":
      return localizeTerm(host, "merchelloOrders_holdSourceDispute", "The customer disputed a payment with their bank.");
    case "LatePayment":
      return localizeTerm(
        host,
        "merchelloOrders_holdSourceLatePayment",
        "A payment arrived after the order was closed, or the customer paid twice.",
      );
    case "FulfilmentProvider":
      return localizeTerm(
        host,
        "merchelloOrders_holdSourceFulfilmentProvider",
        "The fulfilment provider put it on hold. The hold normally ends when they report progress.",
      );
    case "PostPurchase":
      return localizeTerm(
        host,
        "merchelloOrders_holdSourcePostPurchase",
        "The customer can still accept an extra offer. This hold normally ends by itself.",
      );
    case "System":
      return localizeTerm(host, "merchelloOrders_holdSourceSystem", "It was put on hold automatically.");
    default:
      return localizeTerm(
        host,
        "merchelloOrders_holdSourceUnknown",
        "No reason was recorded. Check the timeline before you release it.",
      );
  }
}

/** Explains to staff why releasing an order is risky. */
export function describeHoldWarning(host: object | undefined, warning: OrderHoldWarning): string {
  switch (warning) {
    case "OpenDispute":
      return localizeTerm(
        host,
        "merchelloOrders_holdWarningOpenDispute",
        "The dispute is still open. If you ship now, you can lose both the goods and the money.",
      );
    case "NotFullyPaid":
      return localizeTerm(host, "merchelloOrders_holdWarningNotFullyPaid", "The order is not paid in full.");
    case "Refunded":
      return localizeTerm(
        host,
        "merchelloOrders_holdWarningRefunded",
        "Money was paid back on this order. Check that the customer still expects it.",
      );
    case "MissingStock":
      return localizeTerm(
        host,
        "merchelloOrders_holdWarningMissingStock",
        "There is not enough stock for every item.",
      );
    case "PendingPostPurchaseCharge":
      return localizeTerm(
        host,
        "merchelloOrders_holdWarningPendingCharge",
        "A payment for an extra item is not settled yet. Wait for the result, or check it with the payment provider.",
      );
    case "PostPurchaseItemMissing":
      return localizeTerm(
        host,
        "merchelloOrders_holdWarningItemMissing",
        "The customer paid for an extra item that is not on the order. Add it or pay it back first.",
      );
    default:
      return warning;
  }
}
