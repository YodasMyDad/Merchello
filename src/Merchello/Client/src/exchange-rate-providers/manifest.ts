
import { MERCHELLO_PROVIDER_EXCHANGE_RATES_WORKSPACE_ALIAS } from "@providers/types/provider-category.types.js";
import { MERCHELLO_PROVIDER_EXCHANGE_RATES_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Child workspace for exchange rate providers (under Providers subtree)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_EXCHANGE_RATES_WORKSPACE_ALIAS,
    name: "Merchello Exchange Rate Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloExchangeRateProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_EXCHANGE_RATES_ENTITY_TYPE,
    },
  },

  // Workspace view for exchange rate providers
  {
    type: "workspaceView",
    alias: "Merchello.Providers.ExchangeRateProviders.View",
    name: "Exchange Rate Providers View",
    js: () => import("@exchange-rate-providers/components/exchange-rate-providers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_exchangeRates",
      pathname: "exchange-rates",
      icon: "icon-globe",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_PROVIDER_EXCHANGE_RATES_WORKSPACE_ALIAS,
      },
    ],
  },

  // Modal for configuring an exchange rate provider
  {
    type: "modal",
    alias: "Merchello.ExchangeRateProvider.Config.Modal",
    name: "Exchange Rate Provider Configuration Modal",
    js: () => import("@exchange-rate-providers/modals/exchange-rate-provider-config-modal.element.js"),
  },

  // Modal for testing an exchange rate provider
  {
    type: "modal",
    alias: "Merchello.ExchangeRateProvider.Test.Modal",
    name: "Exchange Rate Provider Test Modal",
    js: () => import("@exchange-rate-providers/modals/test-provider-modal.element.js"),
  },
];
