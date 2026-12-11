import type { ManifestPropertyEditorUi } from "@umbraco-cms/backoffice/property-editor";

export const manifests: ManifestPropertyEditorUi[] = [
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.ProductTypePicker",
    name: "Merchello Product Type Picker",
    element: () => import("@property-editors/product-type-picker/property-editor-ui-product-type-picker.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_productTypePickerLabel",
      icon: "icon-tags",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
      settings: {
        properties: [
          {
            alias: "maxItems",
            label: "#merchelloPropertyEditors_maxItemsLabel",
            description: "{#merchelloPropertyEditors_maxProductTypesDescription}",
            propertyEditorUiAlias: "Umb.PropertyEditorUi.Integer",
            config: [{ alias: "validationRange", value: { min: 0 } }],
          },
        ],
        defaultData: [{ alias: "maxItems", value: 1 }],
      },
    },
  },
];
