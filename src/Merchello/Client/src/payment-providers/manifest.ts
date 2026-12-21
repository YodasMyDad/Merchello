
import { MERCHELLO_PROVIDER_PAYMENTS_WORKSPACE_ALIAS } from "@providers/types/provider-category.types.js";
import { MERCHELLO_PROVIDER_PAYMENTS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Child workspace for payment providers (under Providers subtree)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_PAYMENTS_WORKSPACE_ALIAS,
    name: "Merchello Payment Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloPaymentProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_PAYMENTS_ENTITY_TYPE,
    },
  },

  // Workspace view for payment providers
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
        match: MERCHELLO_PROVIDER_PAYMENTS_WORKSPACE_ALIAS,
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

