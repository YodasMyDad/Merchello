import { MERCHELLO_PROVIDER_TAX_WORKSPACE_ALIAS } from "@providers/types/provider-category.types.js";
import { MERCHELLO_PROVIDER_TAX_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // ============================================
  // Tax Providers (under Providers subtree)
  // ============================================
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_TAX_WORKSPACE_ALIAS,
    name: "Merchello Tax Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloTaxProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_TAX_ENTITY_TYPE,
    },
  },

  // Workspace view for tax providers list
  {
    type: "workspaceView",
    alias: "Merchello.Providers.TaxProviders.View",
    name: "Tax Providers View",
    js: () => import("@tax/components/tax-providers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_tax",
      pathname: "tax",
      icon: "icon-calculator",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_PROVIDER_TAX_WORKSPACE_ALIAS,
      },
    ],
  },

  // ============================================
  // Modals
  // ============================================

  // Tax group modal (handles both create and edit)
  {
    type: "modal",
    alias: "Merchello.TaxGroup.Modal",
    name: "Merchello Tax Group Modal",
    js: () => import("@tax/modals/tax-group-modal.element.js"),
  },

  // Tax rate modal (handles both create and edit for geographic rates)
  {
    type: "modal",
    alias: "Merchello.TaxRate.Modal",
    name: "Merchello Tax Rate Modal",
    js: () => import("@tax/modals/tax-rate-modal.element.js"),
  },

  // Tax provider config modal
  {
    type: "modal",
    alias: "Merchello.TaxProviderConfig.Modal",
    name: "Merchello Tax Provider Config Modal",
    js: () => import("@tax/modals/tax-provider-config-modal.element.js"),
  },

  // Test tax provider modal
  {
    type: "modal",
    alias: "Merchello.TestTaxProvider.Modal",
    name: "Merchello Test Tax Provider Modal",
    js: () => import("@tax/modals/test-tax-provider-modal.element.js"),
  },

  // Shipping tax override modal
  {
    type: "modal",
    alias: "Merchello.ShippingTaxOverride.Modal",
    name: "Merchello Shipping Tax Override Modal",
    js: () => import("@tax/modals/shipping-tax-override-modal.element.js"),
  },
];
