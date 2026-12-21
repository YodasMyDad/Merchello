import { MERCHELLO_PROVIDER_FULFILMENT_WORKSPACE_ALIAS } from "@providers/types/provider-category.types.js";
import { MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Child workspace for fulfilment providers (under Providers subtree)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_FULFILMENT_WORKSPACE_ALIAS,
    name: "Merchello Fulfilment Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloFulfilmentProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE,
    },
  },

  // Workspace view for fulfilment providers
  {
    type: "workspaceView",
    alias: "Merchello.Providers.FulfilmentProviders.View",
    name: "Fulfilment Providers View",
    js: () => import("@fulfilment-providers/components/fulfilment-providers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_fulfilment",
      pathname: "fulfilment",
      icon: "icon-box",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_PROVIDER_FULFILMENT_WORKSPACE_ALIAS,
      },
    ],
  },

  // Configuration modal
  {
    type: "modal",
    alias: "Merchello.FulfilmentProvider.Config.Modal",
    name: "Fulfilment Provider Configuration Modal",
    js: () => import("@fulfilment-providers/modals/fulfilment-provider-config-modal.element.js"),
  },

  // Test modal
  {
    type: "modal",
    alias: "Merchello.TestFulfilmentProvider.Modal",
    name: "Test Fulfilment Provider Modal",
    js: () => import("@fulfilment-providers/modals/test-provider-modal.element.js"),
  },
];
