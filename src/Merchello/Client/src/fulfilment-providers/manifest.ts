export const manifests: Array<UmbExtensionManifest> = [
  // Workspace view for fulfilment providers (under Providers workspace)
  {
    type: "workspaceView",
    alias: "Merchello.Providers.FulfilmentProviders.View",
    name: "Fulfilment Providers View",
    js: () => import("@fulfilment-providers/components/fulfilment-providers-list.element.js"),
    weight: 75,
    meta: {
      label: "#merchello_fulfilment",
      pathname: "fulfilment",
      icon: "icon-box",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Providers.Workspace",
      },
      {
        alias: "Merchello.Condition.StoreMode",
        match: "advanced",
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
