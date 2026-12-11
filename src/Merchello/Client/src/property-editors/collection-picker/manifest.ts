import type { ManifestPropertyEditorUi } from "@umbraco-cms/backoffice/property-editor";

export const manifests: ManifestPropertyEditorUi[] = [
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.CollectionPicker",
    name: "Merchello Collection Picker",
    element: () => import("@property-editors/collection-picker/property-editor-ui-collection-picker.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_collectionPickerLabel",
      icon: "icon-folder",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
      settings: {
        properties: [
          {
            alias: "maxItems",
            label: "#merchelloPropertyEditors_maxItemsLabel",
            description: "{#merchelloPropertyEditors_maxCollectionsDescription}",
            propertyEditorUiAlias: "Umb.PropertyEditorUi.Integer",
            config: [{ alias: "validationRange", value: { min: 0 } }],
          },
        ],
        defaultData: [{ alias: "maxItems", value: 1 }],
      },
    },
  },
];
