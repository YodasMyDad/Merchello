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

import { MerchelloAnalyticsTreeDataSource } from "@analytics/tree/analytics-tree.data-source.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  MERCHELLO_ANALYTICS_COHORTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_DIMENSIONS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_INVENTORY_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_PAYMENTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_PRODUCTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_TAX_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

describe("MerchelloAnalyticsTreeDataSource", () => {
  beforeEach(() => {
    mockPermissions = null;
  });

  it("returns all 6 specialist analytics reports under Analytics root", async () => {
    const ds = new MerchelloAnalyticsTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);
    const items = result.data!.items;

    expect(items).toHaveLength(6);
    expect(items.map((i) => i.entityType)).toEqual([
      MERCHELLO_ANALYTICS_TAX_ENTITY_TYPE,
      MERCHELLO_ANALYTICS_PRODUCTS_ENTITY_TYPE,
      MERCHELLO_ANALYTICS_DIMENSIONS_ENTITY_TYPE,
      MERCHELLO_ANALYTICS_PAYMENTS_ENTITY_TYPE,
      MERCHELLO_ANALYTICS_INVENTORY_ENTITY_TYPE,
      MERCHELLO_ANALYTICS_COHORTS_ENTITY_TYPE,
    ]);
    for (const item of items) {
      expect(item.parent).toEqual({ unique: null, entityType: MERCHELLO_ANALYTICS_ENTITY_TYPE });
      expect(item.ancestors).toEqual([{ unique: null, entityType: MERCHELLO_ANALYTICS_ENTITY_TYPE }]);
      expect(item.name.startsWith("#")).toBe(true);
    }
  });

  it("returns empty items when user lacks reportsRead permission", async () => {
    mockPermissions = new Set([MERCHELLO_PERMISSIONS.ordersRead]);
    const ds = new MerchelloAnalyticsTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);

    expect(result.data!.items).toEqual([]);
  });
});
