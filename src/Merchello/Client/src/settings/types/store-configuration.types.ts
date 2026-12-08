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
};

export type SettingsTabKey =
  | "store"
  | "policies"
  | "checkout"
  | "email"
  | "ucp"
  | "mcp"
  | "order-statuses"
  | "document-templates"
  | "search"
  | "config-sync";

export interface RichTextEditorValue {
  markup: string;
  blocks: unknown;
}
