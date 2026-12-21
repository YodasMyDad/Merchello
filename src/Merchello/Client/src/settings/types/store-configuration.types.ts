import type {
  StoreConfigurationAbandonedCheckoutDto,
  StoreConfigurationBackInStockDto,
  StoreConfigurationCheckoutDto,
  StoreConfigurationDto,
  StoreConfigurationEmailDto,
  StoreConfigurationEmailThemeDto,
  StoreConfigurationInvoiceRemindersDto,
  StoreConfigurationMcpDto,
  StoreConfigurationOrderTermsDto,
  StoreConfigurationPoliciesDto,
  StoreConfigurationReturnsDto,
  StoreConfigurationReviewsDto,
  StoreConfigurationStorePanelDto,
  StoreConfigurationUcpDto,
} from "@api/merchello-api.js";

export type {
  StoreConfigurationDto,
  StoreConfigurationStorePanelDto,
  StoreConfigurationInvoiceRemindersDto,
  StoreConfigurationPoliciesDto,
  StoreConfigurationOrderTermsDto,
  StoreConfigurationCheckoutDto,
  StoreConfigurationAbandonedCheckoutDto,
  StoreConfigurationEmailDto,
  StoreConfigurationEmailThemeDto,
  StoreConfigurationUcpDto,
  StoreConfigurationMcpDto,
  StoreConfigurationReturnsDto,
  StoreConfigurationBackInStockDto,
  StoreConfigurationReviewsDto,
};

export type SettingsTabKey =
  | "store"
  | "policies"
  | "order-statuses"
  | "document-templates"
  | "checkout"
  | "checkout-appearance"
  | "checkout-flow"
  | "returns"
  | "reviews"
  | "email"
  | "ucp"
  | "mcp"
  | "config-sync";

export interface RichTextEditorValue {
  markup: string;
  blocks: unknown;
}
