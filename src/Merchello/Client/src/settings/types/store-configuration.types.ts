import type {
  StoreConfigurationAbandonedCheckoutDto,
  StoreConfigurationCheckoutDto,
  StoreConfigurationDto,
  StoreConfigurationEmailDto,
  StoreConfigurationEmailThemeDto,
  StoreConfigurationInvoiceRemindersDto,
  StoreConfigurationMcpDto,
  StoreConfigurationOrderTermsDto,
  StoreConfigurationPoliciesDto,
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
