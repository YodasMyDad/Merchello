import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { CustomersDictionary } from "@localization/dictionaries/en/customers.js";

/**
 * US English (`en-US`) delta overrides for Merchello Customers & Privacy dictionary.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const customersEnUs: PartialDictionaryOf<CustomersDictionary> = {
  merchelloCustomers: {
    showAnonymised: "Show anonymized",
    showAnonymisedCustomers: "Show anonymized customers",
    anonymisedBadge: "Anonymized",
    anonymisedOnDate: "Anonymized on %0%",
    ordersHeaderTooltip: "Active and completed orders (excludes canceled)",
    ordersCellTooltip:
      "Active and completed orders (click orders icon to view all including canceled)",
    customerAnonymisedHeadline: "Customer anonymized",
    anonymisedReadOnlyTitle: "Customer PII anonymized (read-only)",
    anonymisedReadOnlyWithDate:
      "This customer was anonymized on %0%. Profile edits, merges, and further erasure are permanently disabled.",
    anonymisedReadOnlyWithoutDate:
      "This customer was anonymized. Profile edits, merges, and further erasure are permanently disabled.",
    phonePlaceholder: "+1 (555) 123-4567",
    anonymiseErasePii: "Anonymize / Erase PII (GDPR)",
    anonymiseOrEraseLabel: "Anonymize or erase customer PII (GDPR)",
    deleteCustomerConfirmMessage:
      "Permanently delete %0%? This revokes any saved payment methods and removes the customer record. Customers with orders or financial history cannot be hard-deleted and must use GDPR Anonymization instead.",
    anonymiseEraseModalHeadline: "Anonymize / Erase customer PII (GDPR)",
    failedToAnonymiseCustomer: "Failed to anonymize customer.",
    customerPiiAnonymised: "Customer PII anonymized",
    erasureCompleteDescription:
      "Pseudonymized as %0% on %1%. Financial totals, tax jurisdictions, and accounting records remain intact.",
    openOrdersWarning:
      "Invoices: %0%. Scrubbing shipping details before fulfillment completes may prevent delivery.",
    acknowledgeOpenOrdersText:
      "I understand open orders are in flight and explicitly authorize erasing PII now",
    anonymiseAndErasePii: "Anonymize & erase PII",
    anonymising: "Anonymizing...",
  },
};
