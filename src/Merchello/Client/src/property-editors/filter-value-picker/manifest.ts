import type { ManifestPropertyEditorUi } from "@umbraco-cms/backoffice/property-editor";

export const manifests: ManifestPropertyEditorUi[] = [
  {
    type: "propertyEditorUi",
    alias: "Merchello.PropertyEditorUi.FilterValuePicker",
    name: "Merchello Filter Value Picker",
    element: () => import("@property-editors/filter-value-picker/property-editor-ui-filter-value-picker.element.js"),
    meta: {
      label: "#merchelloPropertyEditors_filterValuePickerLabel",
      icon: "icon-tags",
      group: "Merchello",
      propertyEditorSchemaAlias: "Umbraco.Plain.String",
      settings: {
        properties: [
          {
            alias: "maxItems",
            label: "#merchelloPropertyEditors_maxItemsLabel",
            description: "{#merchelloPropertyEditors_maxFiltersDescription}",
            propertyEditorUiAlias: "Umb.PropertyEditorUi.Integer",
            config: [{ alias: "validationRange", value: { min: 0 } }],
          },
          {
            alias: "filterGroupId",
            label: "#merchelloPropertyEditors_restrictToGroupLabel",
            description: "{#merchelloPropertyEditors_restrictToGroupDescription}",
            propertyEditorUiAlias: "Merchello.PropertyEditorUi.FilterGroupPicker",
          },
        ],
        defaultData: [{ alias: "maxItems", value: 0 }],
      },
    },
  },
];
