
export const manifests: Array<UmbExtensionManifest> = [
  // Tree Repository
  {
    type: "repository",
    alias: "Merchello.Tree.Repository",
    name: "Merchello Tree Repository",
    api: () => import("@tree/services/tree-repository.js"),
  },

  // Tree
  {
    type: "tree",
    kind: "default",
    alias: "Merchello.Tree",
    name: "Merchello Tree",
    meta: {
      repositoryAlias: "Merchello.Tree.Repository",
    },
  },

  // Tree Item (for rendering tree nodes)
  {
    type: "treeItem",
    kind: "default",
    alias: "Merchello.TreeItem",
    name: "Merchello Tree Item",
    forEntityTypes: [
      "merchello-customers",
      "merchello-product-import-export",
      "merchello-discounts",
      "merchello-suppliers",
      "merchello-warehouses",
      "merchello-shipping",
      "merchello-emails",
      "merchello-upsells",
    ],
  },
];
