import { localizeTerm } from "@localization/utils/localize.js";

function humanizeGatewayToken(raw: string): string {
  const cleaned = raw.replace(/[_-]+/g, " ").trim().toLowerCase();
  return cleaned.length > 0 ? cleaned.charAt(0).toUpperCase() + cleaned.slice(1) : raw;
}

/**
 * Formats a raw payment provider dispute status code (Stripe/PayPal/Braintree)
 * into a localized merchant-friendly label.
 */
export function formatDisputeStatus(host: object | undefined, status?: string | null): string {
  const trimmed = status?.trim();
  if (!trimmed) {
    return localizeTerm(host, "merchelloOrders_disputeStatusOpen", "open");
  }

  switch (trimmed.toLowerCase()) {
    case "open":
    case "disputed":
      return localizeTerm(host, "merchelloOrders_disputeStatusOpen", "open");
    case "won":
      return localizeTerm(host, "merchelloOrders_disputeStatusWon", "Won");
    case "lost":
      return localizeTerm(host, "merchelloOrders_disputeStatusLost", "Lost");
    case "resolved":
      return localizeTerm(host, "merchelloOrders_disputeStatusResolved", "Resolved");
    case "resolved_unknown":
      return localizeTerm(host, "merchelloOrders_disputeStatusResolvedUnknown", "Resolved (review required)");
    case "needs_response":
      return localizeTerm(host, "merchelloOrders_disputeStatusNeedsResponse", "Needs response");
    case "warning_needs_response":
      return localizeTerm(host, "merchelloOrders_disputeStatusWarningNeedsResponse", "Warning — needs response");
    case "under_review":
      return localizeTerm(host, "merchelloOrders_disputeStatusUnderReview", "Under review");
    case "warning_under_review":
      return localizeTerm(host, "merchelloOrders_disputeStatusWarningUnderReview", "Warning — under review");
    case "warning_closed":
      return localizeTerm(host, "merchelloOrders_disputeStatusWarningClosed", "Warning closed");
    case "accepted":
    case "auto_accepted":
      return localizeTerm(host, "merchelloOrders_disputeStatusAccepted", "Accepted");
    case "expired":
      return localizeTerm(host, "merchelloOrders_disputeStatusExpired", "Expired");
    default:
      return humanizeGatewayToken(trimmed);
  }
}

/**
 * Formats a raw payment provider dispute reason code (Stripe/PayPal/Braintree)
 * into a localized merchant-friendly label.
 */
export function formatDisputeReason(host: object | undefined, reason?: string | null): string | null {
  const trimmed = reason?.trim();
  if (!trimmed) {
    return null;
  }

  switch (trimmed.toLowerCase()) {
    case "fraudulent":
    case "fraud":
      return localizeTerm(host, "merchelloOrders_disputeReasonFraudulent", "Fraudulent");
    case "duplicate":
      return localizeTerm(host, "merchelloOrders_disputeReasonDuplicate", "Duplicate");
    case "product_not_received":
    case "item_not_received":
    case "merchandise_or_service_not_received":
      return localizeTerm(host, "merchelloOrders_disputeReasonProductNotReceived", "Product not received");
    case "product_unacceptable":
    case "merchandise_or_service_not_as_described":
    case "not_as_described":
      return localizeTerm(host, "merchelloOrders_disputeReasonProductUnacceptable", "Product unacceptable");
    case "subscription_canceled":
    case "subscription_cancelled":
    case "canceled_recurring_billing":
    case "cancelled_recurring_billing":
      return localizeTerm(host, "merchelloOrders_disputeReasonSubscriptionCancelled", "Subscription cancelled");
    case "unrecognized":
    case "unrecognised":
      return localizeTerm(host, "merchelloOrders_disputeReasonUnrecognised", "Unrecognised");
    case "credit_not_processed":
      return localizeTerm(host, "merchelloOrders_disputeReasonCreditNotProcessed", "Credit not processed");
    case "general":
    case "chargeback":
      return localizeTerm(host, "merchelloOrders_disputeReasonGeneral", "General dispute");
    case "unauthorized":
    case "unauthorised":
      return localizeTerm(host, "merchelloOrders_disputeReasonUnauthorised", "Unauthorised");
    case "incorrect_amount":
      return localizeTerm(host, "merchelloOrders_disputeReasonIncorrectAmount", "Incorrect amount");
    default:
      return humanizeGatewayToken(trimmed);
  }
}
