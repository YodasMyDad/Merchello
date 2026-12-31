import { MERCHELLO_CUSTOMERS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Workspace for customers (when clicking "Customers" in tree)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Customers.Workspace",
    name: "Merchello Customers Workspace",
    api: () => import("@customers/contexts/customers-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_CUSTOMERS_ENTITY_TYPE,
    },
  },

  // Workspace view - the customers list
  {
    type: "workspaceView",
    alias: "Merchello.Customers.ListView",
    name: "Customers List View",
    js: () => import("@customers/components/customers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_customers",
      pathname: "list",
      icon: "icon-users",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Customers.Workspace",
      },
    ],
  },

  // Workspace view - the segments list (tab in Customers workspace)
  {
    type: "workspaceView",
    alias: "Merchello.Customers.SegmentsView",
    name: "Customer Segments View",
    js: () => import("@customers/components/segments-list.element.js"),
    weight: 90,
    meta: {
      label: "#merchello_segments",
      pathname: "segments",
      icon: "icon-filter",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Customers.Workspace",
      },
    ],
  },

  // Customer create modal
  {
    type: "modal",
    alias: "Merchello.Customer.Create.Modal",
    name: "Customer Create Modal",
    js: () => import("@customers/modals/customer-create-modal.element.js"),
  },

  // Customer edit modal
  {
    type: "modal",
    alias: "Merchello.Customer.Edit.Modal",
    name: "Customer Edit Modal",
    js: () => import("@customers/modals/customer-edit-modal.element.js"),
  },

  // Customer address modal
  {
    type: "modal",
    alias: "Merchello.Customer.Address.Modal",
    name: "Customer Address Modal",
    js: () => import("@customers/modals/customer-address-modal.element.js"),
  },

  // Customer DSAR export modal
  {
    type: "modal",
    alias: "Merchello.Customer.Dsar.Modal",
    name: "Customer DSAR Export Modal",
    js: () => import("@customers/modals/customer-dsar-modal.element.js"),
  },

  // Customer GDPR erasure modal
  {
    type: "modal",
    alias: "Merchello.Customer.Erase.Modal",
    name: "Customer GDPR Erasure Modal",
    js: () => import("@customers/modals/customer-erase-modal.element.js"),
  },

  // What is left to do after a customer was deleted
  {
    type: "modal",
    alias: "Merchello.Customer.Deleted.Modal",
    name: "Customer Deleted Modal",
    js: () => import("@customers/modals/customer-deleted-modal.element.js"),
  },

  // Customer merge modal
  {
    type: "modal",
    alias: "Merchello.Customer.Merge.Modal",
    name: "Customer Merge Modal",
    js: () => import("@customers/modals/customer-merge-modal.element.js"),
  },

  // Customer account activation modal
  {
    type: "modal",
    alias: "Merchello.Customer.AccountActivation.Modal",
    name: "Customer Account Activation Modal",
    js: () => import("@customers/modals/account-activation-modal.element.js"),
  },

  // Customer picker modal (for adding members to segments)
  {
    type: "modal",
    alias: "Merchello.CustomerPicker.Modal",
    name: "Customer Picker Modal",
    js: () => import("@customers/modals/customer-picker-modal.element.js"),
  },

  // Segment picker modal (for discount eligibility)
  {
    type: "modal",
    alias: "Merchello.SegmentPicker.Modal",
    name: "Segment Picker Modal",
    js: () => import("@customers/modals/segment-picker-modal.element.js"),
  },
];
