import type { ProvidersViewPathname } from "@shared/utils/navigation.js";
import {
  MERCHELLO_PROVIDER_ADDRESS_LOOKUP_ENTITY_TYPE,
  MERCHELLO_PROVIDER_EXCHANGE_RATES_ENTITY_TYPE,
  MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE,
  MERCHELLO_PROVIDER_PAYMENTS_ENTITY_TYPE,
  MERCHELLO_PROVIDER_REVIEWS_ENTITY_TYPE,
  MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE,
  MERCHELLO_PROVIDER_SHIPPING_ENTITY_TYPE,
  MERCHELLO_PROVIDER_TAX_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

export interface ProviderCategoryDefinition {
  key: ProvidersViewPathname;
  entityType: string;
  workspaceAlias: string;
  labelKey: string;
  fallbackLabel: string;
  descriptionKey: string;
  fallbackDescription: string;
  icon: string;
  requiresAdvancedMode?: boolean;
  isGlobalOnly?: boolean;
}

export const MERCHELLO_PROVIDER_PAYMENTS_WORKSPACE_ALIAS = "Merchello.Providers.Payments.Workspace";
export const MERCHELLO_PROVIDER_SHIPPING_WORKSPACE_ALIAS = "Merchello.Providers.Shipping.Workspace";
export const MERCHELLO_PROVIDER_TAX_WORKSPACE_ALIAS = "Merchello.Providers.Tax.Workspace";
export const MERCHELLO_PROVIDER_EXCHANGE_RATES_WORKSPACE_ALIAS = "Merchello.Providers.ExchangeRates.Workspace";
export const MERCHELLO_PROVIDER_ADDRESS_LOOKUP_WORKSPACE_ALIAS = "Merchello.Providers.AddressLookup.Workspace";
export const MERCHELLO_PROVIDER_FULFILMENT_WORKSPACE_ALIAS = "Merchello.Providers.Fulfilment.Workspace";
export const MERCHELLO_PROVIDER_REVIEWS_WORKSPACE_ALIAS = "Merchello.Providers.Reviews.Workspace";
export const MERCHELLO_PROVIDER_SEARCH_WORKSPACE_ALIAS = "Merchello.Providers.Search.Workspace";

export const PROVIDER_CATEGORIES: readonly ProviderCategoryDefinition[] = [
  {
    key: "payments",
    entityType: MERCHELLO_PROVIDER_PAYMENTS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_PAYMENTS_WORKSPACE_ALIAS,
    labelKey: "merchello_payments",
    fallbackLabel: "Payments",
    descriptionKey: "merchelloProviders_overviewPaymentsDesc",
    fallbackDescription:
      "Connect payment gateways, express checkout wallets, vaulting, and checkout payment methods.",
    icon: "icon-credit-card",
  },
  {
    key: "shipping",
    entityType: MERCHELLO_PROVIDER_SHIPPING_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_SHIPPING_WORKSPACE_ALIAS,
    labelKey: "merchello_shipping",
    fallbackLabel: "Shipping",
    descriptionKey: "merchelloProviders_overviewShippingDesc",
    fallbackDescription:
      "Configure live carrier rate providers such as FedEx, UPS, or flat-rate calculation plugins.",
    icon: "icon-truck",
  },
  {
    key: "tax",
    entityType: MERCHELLO_PROVIDER_TAX_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_TAX_WORKSPACE_ALIAS,
    labelKey: "merchello_tax",
    fallbackLabel: "Tax",
    descriptionKey: "merchelloProviders_overviewTaxDesc",
    fallbackDescription:
      "Choose between built-in manual tax tables or real-time tax calculation providers.",
    icon: "icon-calculator",
  },
  {
    key: "exchange-rates",
    entityType: MERCHELLO_PROVIDER_EXCHANGE_RATES_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_EXCHANGE_RATES_WORKSPACE_ALIAS,
    labelKey: "merchello_exchangeRates",
    fallbackLabel: "Exchange Rates",
    descriptionKey: "merchelloProviders_overviewExchangeRatesDesc",
    fallbackDescription:
      "Automate multi-currency conversion rates for presentment pricing and reporting.",
    icon: "icon-globe",
  },
  {
    key: "address-lookup",
    entityType: MERCHELLO_PROVIDER_ADDRESS_LOOKUP_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_ADDRESS_LOOKUP_WORKSPACE_ALIAS,
    labelKey: "merchello_addressLookup",
    fallbackLabel: "Address Lookup",
    descriptionKey: "merchelloProviders_overviewAddressLookupDesc",
    fallbackDescription:
      "Enable checkout address autocomplete and postcode validation providers.",
    icon: "icon-map-location",
  },
  {
    key: "fulfilment",
    entityType: MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_FULFILMENT_WORKSPACE_ALIAS,
    labelKey: "merchello_fulfilment",
    fallbackLabel: "Fulfilment",
    descriptionKey: "merchelloProviders_overviewFulfilmentDesc",
    fallbackDescription:
      "Integrate 3PL warehouses, supplier fulfilment pipelines, and automated shipment webhooks.",
    icon: "icon-box",
    requiresAdvancedMode: true,
  },
  {
    key: "reviews",
    entityType: MERCHELLO_PROVIDER_REVIEWS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_REVIEWS_WORKSPACE_ALIAS,
    labelKey: "merchello_reviews",
    fallbackLabel: "Reviews",
    descriptionKey: "merchelloProviders_overviewReviewsDesc",
    fallbackDescription:
      "Select native Merchello product reviews or sync with third-party review platforms.",
    icon: "icon-rate",
  },
  {
    key: "search",
    entityType: MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_PROVIDER_SEARCH_WORKSPACE_ALIAS,
    labelKey: "merchello_search",
    fallbackLabel: "Search",
    descriptionKey: "merchelloProviders_overviewSearchDesc",
    fallbackDescription:
      "Configure storefront catalogue search backends, indexing status, and rebuild triggers.",
    icon: "icon-search",
    isGlobalOnly: true,
  },
];

export function getProviderCategoryByKey(
  key: ProvidersViewPathname,
): ProviderCategoryDefinition {
  const match = PROVIDER_CATEGORIES.find((c) => c.key === key);
  if (!match) {
    throw new Error(`Unknown provider category key: ${key}`);
  }
  return match;
}

export const ALL_PROVIDER_CATEGORY_ENTITY_TYPES: readonly string[] = PROVIDER_CATEGORIES.map(
  (c) => c.entityType,
);
