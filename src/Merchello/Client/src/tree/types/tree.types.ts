import type { UmbTreeItemModel, UmbTreeRootModel } from "@umbraco-cms/backoffice/tree";

export interface MerchelloTreeItemModel extends UmbTreeItemModel {
  entityType: string;
  unique: string;
  name: string;
  hasChildren: boolean;
  isFolder: boolean;
  icon?: string;
  parent: { unique: string | null; entityType: string };
  ancestors?: Array<{ entityType: string; unique: string | null }>;
}

export interface MerchelloTreeRootModel extends UmbTreeRootModel {
  entityType: string;
  unique: null;
  name: string;
  hasChildren: boolean;
  isFolder: boolean;
  icon?: string;
}

// Root entity type (Store Settings root)
export const MERCHELLO_ROOT_ENTITY_TYPE = "merchello-root";

// Store Settings child area entity types
export const MERCHELLO_SETTINGS_GENERAL_ENTITY_TYPE = "merchello-settings-general";
export const MERCHELLO_SETTINGS_ORDERS_ENTITY_TYPE = "merchello-settings-orders";
export const MERCHELLO_SETTINGS_CHECKOUT_ENTITY_TYPE = "merchello-settings-checkout";
export const MERCHELLO_SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE = "merchello-settings-returns-reviews";
export const MERCHELLO_SETTINGS_EMAIL_ENTITY_TYPE = "merchello-settings-email";
export const MERCHELLO_SETTINGS_INTEGRATIONS_ENTITY_TYPE = "merchello-settings-integrations";

// Standalone Configuration & Developer entity types
export const MERCHELLO_DEVELOPER_ENTITY_TYPE = "merchello-developer";
export const MERCHELLO_CONFIG_SYNC_ENTITY_TYPE = "merchello-config-sync";

// Analytics specialist report child entity types (under MERCHELLO_ANALYTICS_ENTITY_TYPE)
export const MERCHELLO_ANALYTICS_TAX_ENTITY_TYPE = "merchello-analytics-tax";
export const MERCHELLO_ANALYTICS_PRODUCTS_ENTITY_TYPE = "merchello-analytics-products";
export const MERCHELLO_ANALYTICS_DIMENSIONS_ENTITY_TYPE = "merchello-analytics-dimensions";
export const MERCHELLO_ANALYTICS_PAYMENTS_ENTITY_TYPE = "merchello-analytics-payments";
export const MERCHELLO_ANALYTICS_INVENTORY_ENTITY_TYPE = "merchello-analytics-inventory";
export const MERCHELLO_ANALYTICS_COHORTS_ENTITY_TYPE = "merchello-analytics-cohorts";

// Provider category child entity types (under MERCHELLO_PROVIDERS_ENTITY_TYPE)
export const MERCHELLO_PROVIDER_PAYMENTS_ENTITY_TYPE = "merchello-provider-payments";
export const MERCHELLO_PROVIDER_SHIPPING_ENTITY_TYPE = "merchello-provider-shipping";
export const MERCHELLO_PROVIDER_TAX_ENTITY_TYPE = "merchello-provider-tax";
export const MERCHELLO_PROVIDER_EXCHANGE_RATES_ENTITY_TYPE = "merchello-provider-exchange-rates";
export const MERCHELLO_PROVIDER_ADDRESS_LOOKUP_ENTITY_TYPE = "merchello-provider-address-lookup";
export const MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE = "merchello-provider-fulfilment";
export const MERCHELLO_PROVIDER_REVIEWS_ENTITY_TYPE = "merchello-provider-reviews";
export const MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE = "merchello-provider-search";

// Main tree item entity types
export const MERCHELLO_ORDERS_ENTITY_TYPE = "merchello-orders";
export const MERCHELLO_PRODUCTS_ENTITY_TYPE = "merchello-products";
export const MERCHELLO_INVENTORY_ENTITY_TYPE = "merchello-inventory";
export const MERCHELLO_CUSTOMERS_ENTITY_TYPE = "merchello-customers";
export const MERCHELLO_COLLECTIONS_ENTITY_TYPE = "merchello-collections";
export const MERCHELLO_FILTERS_ENTITY_TYPE = "merchello-filters";
export const MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE = "merchello-product-types";
export const MERCHELLO_PRODUCT_FEED_ENTITY_TYPE = "merchello-product-feed";
export const MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE = "merchello-product-import-export";
export const MERCHELLO_ANALYTICS_ENTITY_TYPE = "merchello-analytics";
export const MERCHELLO_DISCOUNTS_ENTITY_TYPE = "merchello-discounts";
export const MERCHELLO_SUPPLIERS_ENTITY_TYPE = "merchello-suppliers";
export const MERCHELLO_WAREHOUSES_ENTITY_TYPE = "merchello-warehouses";
export const MERCHELLO_SHIPPING_ENTITY_TYPE = "merchello-shipping";
export const MERCHELLO_EMAILS_ENTITY_TYPE = "merchello-emails";
export const MERCHELLO_PROVIDERS_ENTITY_TYPE = "merchello-providers";
export const MERCHELLO_WEBHOOKS_ENTITY_TYPE = "merchello-webhooks";
export const MERCHELLO_OUTSTANDING_ENTITY_TYPE = "merchello-outstanding";
export const MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE = "merchello-abandoned-checkouts";
export const MERCHELLO_NOTIFICATIONS_ENTITY_TYPE = "merchello-notifications";
export const MERCHELLO_UPSELLS_ENTITY_TYPE = "merchello-upsells";
export const MERCHELLO_GIFT_CARDS_ENTITY_TYPE = "merchello-gift-cards";
export const MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE = "merchello-draft-orders";
export const MERCHELLO_STORES_ENTITY_TYPE = "merchello-stores";
export const MERCHELLO_MARKETS_ENTITY_TYPE = "merchello-markets";
export const MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE = "merchello-subscriptions";
export const MERCHELLO_REVIEWS_ENTITY_TYPE = "merchello-reviews";
export const MERCHELLO_RETURNS_ENTITY_TYPE = "merchello-returns";
export const MERCHELLO_API_KEYS_ENTITY_TYPE = "merchello-api-keys";
export const MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE = "merchello-audit-trail";
