
export const manifests: Array<UmbExtensionManifest> = [
  // Workspace view for payment providers (under Providers workspace)
  {
    type: "workspaceView",
    alias: "Merchello.Providers.PaymentProviders.View",
    name: "Payment Providers View",
    js: () => import("@payment-providers/components/payment-providers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_payments",
      pathname: "payments",
      icon: "icon-credit-card",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Providers.Workspace",
      },
    ],
  },

  // Modal for configuring a payment provider
  {
    type: "modal",
    alias: "Merchello.PaymentProvider.Config.Modal",
    name: "Payment Provider Configuration Modal",
    js: () => import("@payment-providers/modals/payment-provider-config-modal.element.js"),
  },

  // Modal for configuring payment methods within a provider
  {
    type: "modal",
    alias: "Merchello.PaymentMethods.Config.Modal",
    name: "Payment Methods Configuration Modal",
    js: () => import("@payment-providers/modals/payment-methods-config-modal.element.js"),
  },

  // Modal for editing a single payment method's display settings
  {
    type: "modal",
    alias: "Merchello.PaymentMethod.Edit.Modal",
    name: "Payment Method Edit Modal",
    js: () => import("@payment-providers/modals/payment-method-edit-modal.element.js"),
  },

  // Modal for displaying setup instructions
  {
    type: "modal",
    alias: "Merchello.SetupInstructions.Modal",
    name: "Setup Instructions Modal",
    js: () => import("@payment-providers/modals/setup-instructions-modal.element.js"),
  },

  // Modal for testing a payment provider
  {
    type: "modal",
    alias: "Merchello.TestPaymentProvider.Modal",
    name: "Test Payment Provider Modal",
    js: () => import("@payment-providers/modals/test-provider-modal.element.js"),
  },
];

