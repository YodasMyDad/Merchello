export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "localization",
    alias: "Merchello.Localization.En",
    name: "Merchello English Localization",
    meta: {
      culture: "en",
    },
    js: () => import("@localization/en.js"),
  },
];
