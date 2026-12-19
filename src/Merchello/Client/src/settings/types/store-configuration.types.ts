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
  | "checkout"
  | "email"
  | "reviews"
  | "ucp"
  | "mcp"
  | "order-statuses"
  | "return-reasons"
  | "document-templates"
  | "search"
  | "config-sync";

export interface RichTextEditorValue {
  markup: string;
  blocks: unknown;
}
