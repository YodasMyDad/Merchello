import type { ManifestPropertyEditorUi } from "@umbraco-cms/backoffice/property-editor";

export const manifests: ManifestPropertyEditorUi[] = [
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.FilterGroupPicker",
    name: "Merchello Filter Group Picker",
    element: () => import("@property-editors/filter-group-picker/property-editor-ui-filter-group-picker.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_filterGroupPickerLabel",
      icon: "icon-filter",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
      settings: {
        properties: [
          {
            alias: "maxItems",
            label: "#merchelloPropertyEditors_maxItemsLabel",
            description: "{#merchelloPropertyEditors_maxFilterGroupsDescription}",
            propertyEditorUiAlias: "Umb.PropertyEditorUi.Integer",
            config: [{ alias: "validationRange", value: { min: 0 } }],
          },
        ],
        defaultData: [{ alias: "maxItems", value: 1 }],
      },
    },
  },
];
