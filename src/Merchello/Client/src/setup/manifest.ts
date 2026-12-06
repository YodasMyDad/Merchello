export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "condition",
    name: "Merchello Store Mode Condition",
    alias: "Merchello.Condition.StoreMode",
    api: () => import("@setup/conditions/store-mode.condition.js"),
  },
];
