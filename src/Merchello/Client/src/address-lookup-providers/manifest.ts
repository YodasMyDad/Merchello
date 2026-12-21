import { MERCHELLO_PROVIDER_ADDRESS_LOOKUP_WORKSPACE_ALIAS } from "@providers/types/provider-category.types.js";
import { MERCHELLO_PROVIDER_ADDRESS_LOOKUP_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Child workspace for address lookup providers (under Providers subtree)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_ADDRESS_LOOKUP_WORKSPACE_ALIAS,
    name: "Merchello Address Lookup Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloAddressLookupProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_ADDRESS_LOOKUP_ENTITY_TYPE,
    },
  },

  // Workspace view for address lookup providers
  {
    type: "workspaceView",
    alias: "Merchello.Providers.AddressLookupProviders.View",
    name: "Address Lookup Providers View",
    js: () => import("@address-lookup-providers/components/address-lookup-providers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_addressLookup",
      pathname: "address-lookup",
      icon: "icon-map-location",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_PROVIDER_ADDRESS_LOOKUP_WORKSPACE_ALIAS,
      },
    ],
  },

  // Modal for configuring an address lookup provider
  {
    type: "modal",
    alias: "Merchello.AddressLookupProvider.Config.Modal",
    name: "Address Lookup Provider Configuration Modal",
    js: () => import("@address-lookup-providers/modals/address-lookup-provider-config-modal.element.js"),
  },

  // Modal for testing an address lookup provider
  {
    type: "modal",
    alias: "Merchello.AddressLookupProvider.Test.Modal",
    name: "Address Lookup Provider Test Modal",
    js: () => import("@address-lookup-providers/modals/test-provider-modal.element.js"),
  },
];
