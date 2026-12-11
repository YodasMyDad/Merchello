export const manifests: Array<UmbExtensionManifest> = [
  // ============================================
  // Tax Providers (under Providers workspace)
  // ============================================

  // Workspace view for tax providers list (appears as "Tax" tab in Providers workspace)
  {
    type: "workspaceView",
    alias: "Merchello.Providers.TaxProviders.View",
    name: "Tax Providers View",
    js: () => import("@tax/components/tax-providers-list.element.js"),
    weight: 85,
    meta: {
      label: "#merchello_tax",
      pathname: "tax",
      icon: "icon-calculator",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Providers.Workspace",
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
