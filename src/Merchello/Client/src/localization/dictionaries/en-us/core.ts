import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { CoreDictionary } from "@localization/dictionaries/en/core.js";

/**
 * US English (`en-US`) delta overrides for Merchello core dictionary.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const coreEnUs: PartialDictionaryOf<CoreDictionary> = {
  merchello: {
    sidebarCatalogMarketing: "Catalog & Marketing",
    fulfilment: "Fulfillment",
  },
  actionCategories: {
    merchelloCatalog: "Catalog",
    merchelloOrders: "Orders & Fulfillment",
  },
  merchelloPermissions: {
    catalogReadLabel: "View Catalog",
    catalogWriteLabel: "Edit Catalog",
    catalogDeleteLabel: "Delete Catalog Items",
    ordersFulfilLabel: "Fulfill Orders & Shipments",
    ordersFulfilDescription:
      "Create, update, release, and delete shipments and 3PL fulfillment submissions.",
    customersEraseLabel: "Delete & Anonymize Customers",
    customersEraseDescription:
      "Permanently delete customers without orders or execute GDPR Right-to-Erasure anonymization.",
    providersManageDescription:
      "Configure payment, shipping, tax, fulfillment, exchange rate, and address lookup providers and API credentials.",
  },
  uaiToolScope: {
    "merchello-catalog-readLabel": "Merchello Catalog (Read)",
  },
  merchelloCommon: {
    cancelling: "Canceling...",
    region: "State / Province",
    city: "City",
    postcode: "ZIP / Postal code",
  },
  merchelloStatus: {
    authorised: "Authorized",
    readyToFulfil: "Ready to Fulfill",
    cancelled: "Canceled",
  },
};
