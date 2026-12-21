import { localizeTerm } from "@localization/utils/localize.js";
import { MarketingOptInLevel, type CustomerListItemDto } from "@customers/types/customer.types.js";

export type MarketingBadgeVariant = "confirmed" | "single" | "pending" | "unsubscribed";

export interface MarketingStatusMeta {
  variant: MarketingBadgeVariant;
  label: string;
}

/**
 * Checks whether a marketing opt-in level value represents PendingConfirmation
 * (supports numeric enum value 30 or serialized enum string "PendingConfirmation").
 */
export function isPendingMarketingConfirmation(level?: MarketingOptInLevel | number | string | null): boolean {
  return level === MarketingOptInLevel.PendingConfirmation || level === "PendingConfirmation";
}

/**
 * Checks whether a marketing opt-in level value represents ConfirmedOptIn
 * (supports numeric enum value 20 or serialized enum string "ConfirmedOptIn").
 */
export function isConfirmedMarketingOptIn(level?: MarketingOptInLevel | number | string | null): boolean {
  return level === MarketingOptInLevel.ConfirmedOptIn || level === "ConfirmedOptIn";
}

/**
 * Resolves the localized status label and semantic badge variant for a customer's marketing consent state.
 */
export function getMarketingStatusMeta(
  host: object | undefined,
  customer: Pick<CustomerListItemDto, "acceptsMarketing" | "marketingOptInLevel">,
): MarketingStatusMeta {
  if (customer.acceptsMarketing) {
    if (isConfirmedMarketingOptIn(customer.marketingOptInLevel)) {
      return {
        variant: "confirmed",
        label: localizeTerm(host, "merchelloCustomers_marketingOptInConfirmed", "Confirmed opt-in"),
      };
    }

    return {
      variant: "single",
      label: localizeTerm(host, "merchelloCustomers_marketingOptInSingle", "Single opt-in"),
    };
  }

  if (isPendingMarketingConfirmation(customer.marketingOptInLevel)) {
    return {
      variant: "pending",
      label: localizeTerm(host, "merchelloCustomers_marketingOptInPending", "Pending confirmation"),
    };
  }

  return {
    variant: "unsubscribed",
    label: localizeTerm(host, "merchelloCustomers_marketingStatusNotSubscribed", "Not subscribed"),
  };
}

/**
 * Formats a raw backend marketing consent source identifier (e.g., "double_opt_in_confirmation")
 * into a localized, merchant-friendly label with a graceful title-case fallback for custom sources.
 */
export function formatMarketingConsentSource(host: object | undefined, source?: string | null): string | null {
  const trimmed = source?.trim();
  if (!trimmed) {
    return null;
  }

  const normalized = trimmed.toLowerCase();
  switch (normalized) {
    case "checkout":
      return localizeTerm(host, "merchelloCustomers_marketingSourceCheckout", "Checkout");
    case "express_checkout":
    case "checkout_express":
      return localizeTerm(host, "merchelloCustomers_marketingSourceExpressCheckout", "Express checkout");
    case "account_portal":
      return localizeTerm(host, "merchelloCustomers_marketingSourceAccountPortal", "Account portal");
    case "double_opt_in_confirmation":
      return localizeTerm(
        host,
        "merchelloCustomers_marketingSourceDoubleOptInConfirmation",
        "Double opt-in confirmation",
      );
    case "abandoned_checkout_unsubscribe":
      return localizeTerm(
        host,
        "merchelloCustomers_marketingSourceAbandonedCheckoutUnsubscribe",
        "Abandoned basket unsubscribe",
      );
    case "backoffice":
      return localizeTerm(host, "merchelloCustomers_marketingSourceBackoffice", "Backoffice");
    case "backoffice_create":
      return localizeTerm(host, "merchelloCustomers_marketingSourceBackofficeCreate", "Backoffice (created)");
    case "import":
    case "data_sync":
      return localizeTerm(host, "merchelloCustomers_marketingSourceImport", "Data import");
    case "ucp":
      return localizeTerm(host, "merchelloCustomers_marketingSourceUcp", "UCP protocol");
    case "merge":
    case "customer_merge":
      return localizeTerm(host, "merchelloCustomers_marketingSourceMerge", "Customer merge");
    case "gdpr_erasure":
      return localizeTerm(host, "merchelloCustomers_marketingSourceGdprErasure", "GDPR erasure");
    case "api":
      return localizeTerm(host, "merchelloCustomers_marketingSourceApi", "API");
    default: {
      const words = trimmed.replace(/[_-]+/g, " ").trim();
      return words.length > 0 ? words.charAt(0).toUpperCase() + words.slice(1) : trimmed;
    }
  }
}
