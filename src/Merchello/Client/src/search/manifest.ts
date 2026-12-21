import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  ALL_MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES,
  MERCHELLO_GLOBAL_SEARCH_ALIAS,
  MERCHELLO_SEARCH_PROVIDER_ALIAS,
  MERCHELLO_SEARCH_RESULT_ITEM_ALIAS,
} from "@search/constants.js";

const GLOBAL_SEARCH_PERMISSIONS = [
  MERCHELLO_PERMISSIONS.catalogRead,
  MERCHELLO_PERMISSIONS.ordersRead,
  MERCHELLO_PERMISSIONS.customersRead,
  MERCHELLO_PERMISSIONS.discountsRead,
];

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "searchProvider",
    alias: MERCHELLO_SEARCH_PROVIDER_ALIAS,
    name: "Merchello Search Provider",
    api: () => import("@search/merchello.search-provider.js"),
    meta: {
      label: "Merchello",
    },
  },
  {
    type: "globalSearch",
    alias: MERCHELLO_GLOBAL_SEARCH_ALIAS,
    name: "Merchello Global Search",
    weight: 600,
    api: () => import("@search/merchello-global-search.js"),
    meta: {
      // Umbraco's search-modal renders meta.label literally (without localize.string),
      // matching built-in "Documents" and "Media" manifests.
      label: "Merchello",
      searchProviderAlias: MERCHELLO_SEARCH_PROVIDER_ALIAS,
      sectionAlias: "Merchello.Section",
    },
    conditions: [
      {
        alias: "Umb.Condition.SectionUserPermission",
        match: "Merchello.Section",
      },
      {
        alias: "Merchello.Condition.Permission",
        matchAny: GLOBAL_SEARCH_PERMISSIONS,
      },
    ],
  },
  {
    type: "searchResultItem",
    alias: MERCHELLO_SEARCH_RESULT_ITEM_ALIAS,
    name: "Merchello Search Result Item",
    element: () => import("@search/merchello-search-result-item.element.js"),
    forEntityTypes: ALL_MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES,
  },
];
