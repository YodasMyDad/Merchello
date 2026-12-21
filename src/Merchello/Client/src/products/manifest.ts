import { MERCHELLO_PRODUCTS_TREE_ALIAS } from "@section/manifest.js";
import {
  MERCHELLO_COLLECTIONS_ENTITY_TYPE,
  MERCHELLO_FILTERS_ENTITY_TYPE,
  MERCHELLO_INVENTORY_ENTITY_TYPE,
  MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
  MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

const MERCHELLO_PRODUCTS_TREE_REPOSITORY_ALIAS = "Merchello.Products.Tree.Repository";

export const manifests: Array<UmbExtensionManifest> = [
  // Products sidebar tree repository, tree, and tree items
  {
    type: "repository",
    alias: MERCHELLO_PRODUCTS_TREE_REPOSITORY_ALIAS,
    name: "Merchello Products Tree Repository",
    api: () => import("@products/tree/products-tree.repository.js"),
  },
  {
    type: "tree",
    kind: "default",
    alias: MERCHELLO_PRODUCTS_TREE_ALIAS,
    name: "Merchello Products Tree",
    meta: {
      repositoryAlias: MERCHELLO_PRODUCTS_TREE_REPOSITORY_ALIAS,
    },
  },
  {
    type: "treeItem",
    kind: "default",
    alias: "Merchello.Products.TreeItem",
    name: "Merchello Products Tree Item",
    forEntityTypes: [
      MERCHELLO_PRODUCTS_ENTITY_TYPE,
      MERCHELLO_INVENTORY_ENTITY_TYPE,
      MERCHELLO_COLLECTIONS_ENTITY_TYPE,
      MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
      MERCHELLO_FILTERS_ENTITY_TYPE,
      MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
    ],
  },
  // Create product modal
  {
    type: "modal",
    alias: "Merchello.CreateProduct.Modal",
    name: "Merchello Create Product Modal",
    js: () => import("@products/modals/create-product-modal.element.js"),
  },

  // Option editor modal
  {
    type: "modal",
    alias: "Merchello.OptionEditor.Modal",
    name: "Merchello Option Editor Modal",
    js: () => import("@products/modals/option-editor-modal.element.js"),
  },

  // Variant batch update modal
  {
    type: "modal",
    alias: "Merchello.VariantBatchUpdate.Modal",
    name: "Merchello Variant Batch Update Modal",
    js: () => import("@products/modals/variant-batch-update-modal.element.js"),
  },

  // Clone product modal
  {
    type: "modal",
    alias: "Merchello.CloneProduct.Modal",
    name: "Merchello Clone Product Modal",
    js: () => import("@products/modals/product-clone-modal.element.js"),
  },

  // Bulk edit products modal
  {
    type: "modal",
    alias: "Merchello.BulkEditProducts.Modal",
    name: "Merchello Bulk Edit Products Modal",
    js: () => import("@products/modals/product-bulk-edit-modal.element.js"),
  },

  // URL redirect modal
  {
    type: "modal",
    alias: "Merchello.UrlRedirect.Modal",
    name: "Merchello URL Redirect Modal",
    js: () => import("@products/modals/url-redirect-modal.element.js"),
  },

  // URL redirect CSV import modal
  {
    type: "modal",
    alias: "Merchello.UrlRedirectCsvImport.Modal",
    name: "Merchello URL Redirect CSV Import Modal",
    js: () => import("@products/modals/url-redirect-csv-import-modal.element.js"),
  },

  // Workspace for products list (when clicking "Products" in tree)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Products.Workspace",
    name: "Merchello Products Workspace",
    api: () => import("@products/contexts/products-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE,
    },
  },

  // Workspace view for products list (used when on list route)
  {
    type: "workspaceView",
    alias: "Merchello.Products.Workspace.View",
    name: "Merchello Products View",
    js: () => import("@products/components/products-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_products",
      pathname: "products",
      icon: "icon-box",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Products.Workspace",
      },
    ],
  },

  // Workspace view for product SEO (URL change history, explicit 301/302 redirects & XML sitemap)
  {
    type: "workspaceView",
    alias: "Merchello.Products.SeoView",
    name: "Merchello Product SEO View",
    js: () => import("@products/components/product-seo-view.element.js"),
    weight: 90,
    meta: {
      label: "#merchelloSeo_tabTitle",
      pathname: "seo",
      icon: "icon-sitemap",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Products.Workspace",
      },
    ],
  },
];
