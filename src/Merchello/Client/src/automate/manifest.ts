import type { ManifestPropertyEditorUi } from "@umbraco-cms/backoffice/property-editor";

/**
 * Passive Umbraco Property Editor UIs used by Umbraco.Community.Merchello.Automate
 * trigger and action settings fields (zero runtime dependency on Umbraco Automate).
 * All editors store portable GUIDs or action keys compatible with Umbraco Deploy.
 */
export const manifests: ManifestPropertyEditorUi[] = [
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
];
