import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

/**
 * Localizes order / fulfilment status labels coming from the backend while keeping
 * custom merchant statuses untouched and avoiding the `"partial"` → `"Partially Paid"`
 * collision in `localizeStatusLabel`.
 */
export function localizeFulfilmentStatusLabel(
  host: object | undefined,
  label: string | undefined,
): string {
  const trimmed = (label ?? "").trim();
  if (!trimmed) return "";

  switch (trimmed.toLowerCase()) {
    case "partial":
    case "partially fulfilled":
    case "partially-fulfilled":
      return localizeTerm(host, "merchelloStatus_partiallyFulfilled", "Partially Fulfilled");
    case "awaiting stock":
      return localizeTerm(host, "merchelloOrders_statusAwaitingStock", "Awaiting Stock");
    case "partially shipped":
      return localizeTerm(host, "merchelloOrders_statusPartiallyShipped", "Partially Shipped");
    case "fulfilment failed":
    case "fulfillment failed":
      return localizeTerm(host, "merchelloOrders_statusFulfilmentFailed", "Fulfilment Failed");
    case "assigned":
      return localizeTerm(host, "merchelloOrders_statusAssigned", "Assigned");
    default:
      return localizeStatusLabel(host, trimmed);
  }
}

/**
 * Localizes backend-provided invoice balance labels (`Balance Due`, `Credit Due`, `Balanced`).
 */
export function localizeBalanceStatusLabel(
  host: object | undefined,
  label: string | undefined,
): string {
  const trimmed = (label ?? "").trim();
  if (!trimmed) return "";

  switch (trimmed.toLowerCase()) {
    case "balance due":
      return localizeTerm(host, "merchelloOrders_statusBalanceDue", "Balance Due");
    case "credit due":
      return localizeTerm(host, "merchelloOrders_statusCreditDue", "Credit Due");
    case "balanced":
      return localizeTerm(host, "merchelloOrders_statusBalanced", "Balanced");
    default:
      return localizeStatusLabel(host, trimmed);
  }
}

/**
 * Localizes built-in manual payment method labels while preserving any custom provider options.
 */
export function localizeManualPaymentMethodLabel(
  host: object | undefined,
  value: string,
  fallbackLabel: string,
): string {
  switch (value.trim().toLowerCase()) {
    case "cash":
      return localizeTerm(host, "merchelloOrders_methodCash", "Cash");
    case "check":
    case "cheque":
      return localizeTerm(host, "merchelloOrders_methodCheque", "Cheque");
    case "bank_transfer":
      return localizeTerm(host, "merchelloOrders_methodBankTransfer", "Bank Transfer");
    case "other":
      return localizeTerm(host, "merchelloOrders_methodOther", "Other");
    default:
      return fallbackLabel;
  }
}
