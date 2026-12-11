import type { ManifestPropertyEditorUi } from "@umbraco-cms/backoffice/property-editor";
import type { ManifestModal } from "@umbraco-cms/backoffice/modal";

/**
 * Passive Umbraco Property Editor UIs and searchable picker modals used by
 * Umbraco.Community.Merchello.Automate trigger/action settings and
 * Umbraco.Community.Merchello.AI context resources (zero runtime dependency on
 * Umbraco Automate or Umbraco.AI). All editors store portable GUIDs, keys, or
 * ISO codes compatible with Umbraco Deploy.
 */
export const manifests: Array<ManifestPropertyEditorUi | ManifestModal> = [
  // ============================================
  // Property Editor UIs
  // ============================================
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.WarehousePicker",
    name: "Merchello Warehouse Picker",
    element: () => import("@automate/components/warehouse-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_warehousePickerLabel",
      icon: "icon-box",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.CustomerSegmentPicker",
    name: "Merchello Customer Segment Picker",
    element: () => import("@automate/components/customer-segment-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_customerSegmentPickerLabel",
      icon: "icon-users",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.ProductFeedPicker",
    name: "Merchello Product Feed Picker",
    element: () => import("@automate/components/product-feed-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_productFeedPickerLabel",
      icon: "icon-rss",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.ServerSideActionPicker",
    name: "Merchello Server-Side Action Picker",
    element: () => import("@automate/components/server-side-action-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_serverSideActionPickerLabel",
      icon: "icon-flash",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.StorePicker",
    name: "Merchello Store Picker",
    element: () => import("@automate/components/store-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_storePickerLabel",
      icon: "icon-globe-alt",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.ProductRootPicker",
    name: "Merchello Product Root Picker",
    element: () => import("@automate/components/product-root-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_productRootPickerLabel",
      icon: "icon-shopping-basket",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.CustomerPicker",
    name: "Merchello Customer Picker",
    element: () => import("@automate/components/customer-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_customerPickerLabel",
      icon: "icon-user",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.SupplierPicker",
    name: "Merchello Supplier Picker",
    element: () => import("@automate/components/supplier-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_supplierPickerLabel",
      icon: "icon-truck",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.DiscountPicker",
    name: "Merchello Discount Picker",
    element: () => import("@automate/components/discount-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_discountPickerLabel",
      icon: "icon-tag",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.InvoicePicker",
    name: "Merchello Invoice Picker",
    element: () => import("@automate/components/invoice-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_invoicePickerLabel",
      icon: "icon-receipt-dollar",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.OrderPicker",
    name: "Merchello Fulfillment Order Picker",
    element: () => import("@automate/components/order-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_orderPickerLabel",
      icon: "icon-box-open",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.DraftOrderPicker",
    name: "Merchello Draft Order Picker",
    element: () => import("@automate/components/draft-order-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_draftOrderPickerLabel",
      icon: "icon-document",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.SubscriptionPicker",
    name: "Merchello Subscription Picker",
    element: () => import("@automate/components/subscription-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_subscriptionPickerLabel",
      icon: "icon-sync",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.PaymentPicker",
    name: "Merchello Payment Picker",
    element: () => import("@automate/components/payment-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_paymentPickerLabel",
      icon: "icon-credit-card",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.ShipmentPicker",
    name: "Merchello Shipment Picker",
    element: () => import("@automate/components/shipment-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_shipmentPickerLabel",
      icon: "icon-truck",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.OrderCustomStatusPicker",
    name: "Merchello Order Custom Status Picker",
    element: () => import("@automate/components/order-custom-status-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_orderCustomStatusPickerLabel",
      icon: "icon-badge-check",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.PaymentProviderPicker",
    name: "Merchello Payment Provider Picker",
    element: () => import("@automate/components/payment-provider-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_paymentProviderPickerLabel",
      icon: "icon-credit-card",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.FulfilmentProviderPicker",
    name: "Merchello Fulfilment Provider Picker",
    element: () => import("@automate/components/fulfilment-provider-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_fulfilmentProviderPickerLabel",
      icon: "icon-truck",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.ExchangeRateProviderPicker",
    name: "Merchello Exchange Rate Provider Picker",
    element: () => import("@automate/components/exchange-rate-provider-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_exchangeRateProviderPickerLabel",
      icon: "icon-coins",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.CurrencyPicker",
    name: "Merchello Currency Picker",
    element: () => import("@automate/components/currency-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_currencyPickerLabel",
      icon: "icon-coin-dollar",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.CustomerTagPicker",
    name: "Merchello Customer Tag Picker",
    element: () => import("@automate/components/customer-tag-picker-property-editor.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_customerTagPickerLabel",
      icon: "icon-tags",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
    },
  },

  // ============================================
  // Searchable Entity Picker Modals
  // ============================================
  {
    type: "modal",
    alias: "Merchello.DiscountPicker.Modal",
    name: "Merchello Discount Picker Modal",
    element: () => import("@automate/modals/discount-picker-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.InvoicePicker.Modal",
    name: "Merchello Invoice Picker Modal",
    element: () => import("@automate/modals/invoice-picker-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.OrderPicker.Modal",
    name: "Merchello Fulfillment Order Picker Modal",
    element: () => import("@automate/modals/order-picker-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.DraftOrderPicker.Modal",
    name: "Merchello Draft Order Picker Modal",
    element: () => import("@automate/modals/draft-order-picker-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.SubscriptionPicker.Modal",
    name: "Merchello Subscription Picker Modal",
    element: () => import("@automate/modals/subscription-picker-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.PaymentPicker.Modal",
    name: "Merchello Payment Picker Modal",
    element: () => import("@automate/modals/payment-picker-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.ShipmentPicker.Modal",
    name: "Merchello Shipment Picker Modal",
    element: () => import("@automate/modals/shipment-picker-modal.element.js"),
  },
];
