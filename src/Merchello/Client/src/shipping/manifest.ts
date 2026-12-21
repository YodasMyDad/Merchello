
import { MERCHELLO_PROVIDER_SHIPPING_WORKSPACE_ALIAS } from "@providers/types/provider-category.types.js";
import {
  MERCHELLO_PROVIDER_SHIPPING_ENTITY_TYPE,
  MERCHELLO_SHIPPING_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Simple Mode Shipping workspace (when clicking "Shipping" in tree in Simple Mode)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.SimpleShipping.Workspace",
    name: "Merchello Simple Shipping Workspace",
    api: () => import("@shipping/contexts/simple-shipping-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_SHIPPING_ENTITY_TYPE,
    },
  },

  // Child workspace for shipping providers (under Providers subtree)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_SHIPPING_WORKSPACE_ALIAS,
    name: "Merchello Shipping Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloShippingProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_SHIPPING_ENTITY_TYPE,
    },
  },

  // Workspace view for shipping providers
  {
    type: "workspaceView",
    alias: "Merchello.Providers.ShippingProviders.View",
    name: "Shipping Providers View",
    js: () => import("@shipping/components/shipping-providers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_shipping",
      pathname: "shipping",
      icon: "icon-truck",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_PROVIDER_SHIPPING_WORKSPACE_ALIAS,
      },
    ],
  },

  // NOTE: Shipping options are now managed per-warehouse in the Warehouses section
  // The old "Shipping Options" tab in Providers has been removed

  // Shipping provider configuration modal
  {
    type: "modal",
    alias: "Merchello.ShippingProvider.Config.Modal",
    name: "Shipping Provider Config Modal",
    js: () => import("@shipping/modals/shipping-provider-config-modal.element.js"),
  },

  // Test shipping provider modal
  {
    type: "modal",
    alias: "Merchello.TestProvider.Modal",
    name: "Test Shipping Provider Modal",
    js: () => import("@shipping/modals/test-provider-modal.element.js"),
  },

  // Shipping option detail modal
  {
    type: "modal",
    alias: "Merchello.ShippingOption.Detail.Modal",
    name: "Shipping Option Detail Modal",
    js: () => import("@shipping/modals/shipping-option-detail-modal.element.js"),
  },

  // Shipping cost modal
  {
    type: "modal",
    alias: "Merchello.ShippingCost.Modal",
    name: "Shipping Cost Modal",
    js: () => import("@shipping/modals/shipping-cost-modal.element.js"),
  },

  // Shipping weight tier modal
  {
    type: "modal",
    alias: "Merchello.ShippingWeightTier.Modal",
    name: "Shipping Weight Tier Modal",
    js: () => import("@shipping/modals/shipping-weight-tier-modal.element.js"),
  },

  // Shipping destination exclusion modal
  {
    type: "modal",
    alias: "Merchello.ShippingDestinationExclusion.Modal",
    name: "Shipping Destination Exclusion Modal",
    js: () => import("@shipping/modals/shipping-destination-exclusion-modal.element.js"),
  },

  // Shipping postcode rule modal
  {
    type: "modal",
    alias: "Merchello.ShippingPostcodeRule.Modal",
    name: "Shipping Postcode Rule Modal",
    js: () => import("@shipping/modals/shipping-postcode-rule-modal.element.js"),
  },
];
