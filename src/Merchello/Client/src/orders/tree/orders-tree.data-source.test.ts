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

import { MerchelloOrdersTreeDataSource } from "@orders/tree/orders-tree.data-source.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
  MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE,
  MERCHELLO_ORDERS_ENTITY_TYPE,
  MERCHELLO_OUTSTANDING_ENTITY_TYPE,
  MERCHELLO_RETURNS_ENTITY_TYPE,
  MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

describe("MerchelloOrdersTreeDataSource", () => {
  beforeEach(() => {
    mockPermissions = null;
  });

  it("returns all 5 order lifecycle children with unique entity types and Orders root ancestor", async () => {
    const ds = new MerchelloOrdersTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);
    const items = result.data!.items;

    expect(items).toHaveLength(5);
    expect(items.map((i) => i.entityType)).toEqual([
      MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE,
      MERCHELLO_RETURNS_ENTITY_TYPE,
      MERCHELLO_OUTSTANDING_ENTITY_TYPE,
      MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
      MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
    ]);
    for (const item of items) {
      expect(item.parent).toEqual({ unique: null, entityType: MERCHELLO_ORDERS_ENTITY_TYPE });
      expect(item.ancestors).toEqual([{ unique: null, entityType: MERCHELLO_ORDERS_ENTITY_TYPE }]);
      expect(item.name.startsWith("#")).toBe(true);
    }
  });

  it("returns empty items when user lacks ordersRead and catalogRead permissions", async () => {
    mockPermissions = new Set([MERCHELLO_PERMISSIONS.settingsRead]);
    const ds = new MerchelloOrdersTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);

    expect(result.data!.items).toEqual([]);
  });
});
