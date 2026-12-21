import {
  MERCHELLO_SETTINGS_CHECKOUT_ENTITY_TYPE,
  MERCHELLO_SETTINGS_EMAIL_ENTITY_TYPE,
  MERCHELLO_SETTINGS_GENERAL_ENTITY_TYPE,
  MERCHELLO_SETTINGS_INTEGRATIONS_ENTITY_TYPE,
  MERCHELLO_SETTINGS_ORDERS_ENTITY_TYPE,
  MERCHELLO_SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

export type SettingsAreaKey =
  | "general"
  | "orders"
  | "checkout"
  | "returns-reviews"
  | "email"
  | "integrations";

export interface SettingsAreaDefinition {
  key: SettingsAreaKey;
  entityType: string;
  workspaceAlias: string;
  labelKey: string;
  fallbackLabel: string;
  descriptionKey: string;
  fallbackDescription: string;
  icon: string;
  hasSaveFooter: boolean;
  defaultTab: string;
}

export const MERCHELLO_SETTINGS_GENERAL_WORKSPACE_ALIAS = "Merchello.Settings.General.Workspace";
export const MERCHELLO_SETTINGS_ORDERS_WORKSPACE_ALIAS = "Merchello.Settings.Orders.Workspace";
export const MERCHELLO_SETTINGS_CHECKOUT_WORKSPACE_ALIAS = "Merchello.Settings.Checkout.Workspace";
export const MERCHELLO_SETTINGS_RETURNS_REVIEWS_WORKSPACE_ALIAS =
  "Merchello.Settings.ReturnsReviews.Workspace";
export const MERCHELLO_SETTINGS_EMAIL_WORKSPACE_ALIAS = "Merchello.Settings.Email.Workspace";
export const MERCHELLO_SETTINGS_INTEGRATIONS_WORKSPACE_ALIAS =
  "Merchello.Settings.Integrations.Workspace";
export const MERCHELLO_CONFIG_SYNC_WORKSPACE_ALIAS = "Merchello.ConfigSync.Workspace";

export const SETTINGS_AREAS: readonly SettingsAreaDefinition[] = [
  {
    key: "general",
    entityType: MERCHELLO_SETTINGS_GENERAL_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_SETTINGS_GENERAL_WORKSPACE_ALIAS,
    labelKey: "merchelloSettings_areaGeneralPolicies",
    fallbackLabel: "General & Policies",
    descriptionKey: "merchelloSettings_areaGeneralPoliciesDesc",
    fallbackDescription:
      "Store identity, currency, tax pricing mode, invoice numbering, back-in-stock alerts, and legal policies.",
    icon: "icon-store",
    hasSaveFooter: true,
    defaultTab: "store",
  },
  {
    key: "orders",
    entityType: MERCHELLO_SETTINGS_ORDERS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_SETTINGS_ORDERS_WORKSPACE_ALIAS,
    labelKey: "merchelloSettings_navCategoryOrdersDocuments",
    fallbackLabel: "Orders & Documents",
    descriptionKey: "merchelloSettings_areaOrdersDocumentsDesc",
    fallbackDescription:
      "Manage custom operational order sub-statuses and printable invoice, packing slip, and shipment templates.",
    icon: "icon-bill",
    hasSaveFooter: false,
    defaultTab: "order-statuses",
  },
  {
    key: "checkout",
    entityType: MERCHELLO_SETTINGS_CHECKOUT_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_SETTINGS_CHECKOUT_WORKSPACE_ALIAS,
    labelKey: "merchelloSettings_areaCheckout",
    fallbackLabel: "Checkout",
    descriptionKey: "merchelloSettings_areaCheckoutDesc",
    fallbackDescription:
      "Checkout colours, fonts, live theme preview, guest rules, order notes, consent terms, redirects, and abandoned recovery.",
    icon: "icon-shopping-basket-alt-2",
    hasSaveFooter: true,
    defaultTab: "checkout-appearance",
  },
  {
    key: "returns-reviews",
    entityType: MERCHELLO_SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_SETTINGS_RETURNS_REVIEWS_WORKSPACE_ALIAS,
    labelKey: "merchelloSettings_navCategoryReturnsReviews",
    fallbackLabel: "Returns & Reviews",
    descriptionKey: "merchelloSettings_areaReturnsReviewsDesc",
    fallbackDescription:
      "Configure self-service return windows, return reasons, restocking fees, and product review moderation and invitations.",
    icon: "icon-undo",
    hasSaveFooter: true,
    defaultTab: "returns",
  },
  {
    key: "email",
    entityType: MERCHELLO_SETTINGS_EMAIL_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_SETTINGS_EMAIL_WORKSPACE_ALIAS,
    labelKey: "merchelloSettings_areaEmailBranding",
    fallbackLabel: "Email Branding",
    descriptionKey: "merchelloSettings_areaEmailBrandingDesc",
    fallbackDescription:
      "Default sender identity, SMTP status, email logo, colour palette, and footer social links.",
    icon: "icon-message",
    hasSaveFooter: true,
    defaultTab: "email",
  },
  {
    key: "integrations",
    entityType: MERCHELLO_SETTINGS_INTEGRATIONS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_SETTINGS_INTEGRATIONS_WORKSPACE_ALIAS,
    labelKey: "merchelloSettings_areaIntegrations",
    fallbackLabel: "Integrations",
    descriptionKey: "merchelloSettings_areaIntegrationsDesc",
    fallbackDescription:
      "Configure Universal Commerce Protocol (UCP) capabilities, signing keys, and the built-in AI & MCP server.",
    icon: "icon-wand",
    hasSaveFooter: true,
    defaultTab: "ucp",
  },
];

export function getSettingsAreaByKey(key: SettingsAreaKey): SettingsAreaDefinition {
  const match = SETTINGS_AREAS.find((area) => area.key === key);
  if (!match) {
    throw new Error(`Unknown settings area key: ${key}`);
  }
  return match;
}

export const ALL_SETTINGS_AREA_ENTITY_TYPES: readonly string[] = SETTINGS_AREAS.map(
  (area) => area.entityType,
);

export const SAVEABLE_SETTINGS_WORKSPACE_ALIASES: readonly string[] = SETTINGS_AREAS.filter(
  (area) => area.hasSaveFooter,
).map((area) => area.workspaceAlias);
