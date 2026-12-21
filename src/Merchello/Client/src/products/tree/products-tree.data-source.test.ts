import { beforeEach, describe, expect, it, vi } from "vitest";

let mockPermissions: Set<string> | null = null;

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbControllerBase: class {},
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  getCurrentUserPermissions: () => Promise.resolve({ permissions: [] }),
  hasAnyPermission: (verbs: readonly string[]) =>
    mockPermissions === null || verbs.some((v) => mockPermissions!.has(v)),
}));

import { MerchelloProductsTreeDataSource } from "@products/tree/products-tree.data-source.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  MERCHELLO_COLLECTIONS_ENTITY_TYPE,
  MERCHELLO_FILTERS_ENTITY_TYPE,
  MERCHELLO_INVENTORY_ENTITY_TYPE,
  MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
  MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

describe("MerchelloProductsTreeDataSource", () => {
  beforeEach(() => {
    mockPermissions = null;
  });

  it("returns all 5 catalogue children under Products root without a StoreMode gate", async () => {
    const ds = new MerchelloProductsTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);
    const items = result.data!.items;

    expect(items).toHaveLength(5);
    expect(items.map((i) => i.entityType)).toEqual([
      MERCHELLO_INVENTORY_ENTITY_TYPE,
      MERCHELLO_COLLECTIONS_ENTITY_TYPE,
      MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
      MERCHELLO_FILTERS_ENTITY_TYPE,
      MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
    ]);
    for (const item of items) {
      expect(item.parent).toEqual({ unique: null, entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE });
      expect(item.ancestors).toEqual([{ unique: null, entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE }]);
      expect(item.name.startsWith("#")).toBe(true);
    }
  });

  it("returns empty items when user lacks catalogRead permission", async () => {
    mockPermissions = new Set([MERCHELLO_PERMISSIONS.ordersRead]);
    const ds = new MerchelloProductsTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);

    expect(result.data!.items).toEqual([]);
  });
});
