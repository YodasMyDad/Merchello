import type { ManifestPropertyEditorUi } from "@umbraco-cms/backoffice/property-editor";

export const manifests: ManifestPropertyEditorUi[] = [
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.ProductPicker",
    name: "Merchello Product Picker",
    element: () => import("@property-editors/product-picker/property-editor-ui-product-picker.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_productPickerLabel",
      icon: "icon-box",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
      settings: {
        properties: [
          {
            alias: "minItems",
            label: "#merchelloPropertyEditors_minItemsLabel",
            description: "{#merchelloPropertyEditors_minProductsDescription}",
            propertyEditorUiAlias: "Umb.PropertyEditorUi.Integer",
            config: [{ alias: "validationRange", value: { min: 0 } }],
          },
          {
            alias: "maxItems",
            label: "#merchelloPropertyEditors_maxItemsLabel",
            description: "{#merchelloPropertyEditors_maxProductsDescription}",
            propertyEditorUiAlias: "Umb.PropertyEditorUi.Integer",
            config: [{ alias: "validationRange", value: { min: 0 } }],
          },
          {
            alias: "collectionIds",
            label: "#merchelloPropertyEditors_restrictToCollectionsLabel",
            description: "{#merchelloPropertyEditors_restrictToCollectionsDescription}",
            propertyEditorUiAlias: "Merchello.PropertyEditorUi.CollectionPicker",
          },
          {
            alias: "productTypeIds",
            label: "#merchelloPropertyEditors_restrictToProductTypesLabel",
            description: "{#merchelloPropertyEditors_restrictToProductTypesDescription}",
            propertyEditorUiAlias: "Merchello.PropertyEditorUi.ProductTypePicker",
          },
          {
            alias: "filterValueIds",
            label: "#merchelloPropertyEditors_restrictToFilterValuesLabel",
            description: "{#merchelloPropertyEditors_restrictToFilterValuesDescription}",
            propertyEditorUiAlias: "Merchello.PropertyEditorUi.FilterValuePicker",
          },
        ],
        defaultData: [
          { alias: "minItems", value: 0 },
          { alias: "maxItems", value: 1 },
        ],
      },
    },
  },
];
