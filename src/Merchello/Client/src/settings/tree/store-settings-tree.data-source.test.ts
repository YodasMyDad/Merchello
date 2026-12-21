import { beforeEach, describe, expect, it, vi } from "vitest";

let mockPermissions: Set<string> | null = null;

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbControllerBase: class {},
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  getCurrentUserPermissions: () => Promise.resolve({ permissions: [] }),
  hasPermission: (verb: string) => mockPermissions === null || mockPermissions.has(verb),
}));

import { MerchelloStoreSettingsTreeDataSource } from "@settings/tree/store-settings-tree.data-source.js";
import {
  MERCHELLO_ROOT_ENTITY_TYPE,
  MERCHELLO_SETTINGS_CHECKOUT_ENTITY_TYPE,
  MERCHELLO_SETTINGS_GENERAL_ENTITY_TYPE,
  MERCHELLO_SETTINGS_INTEGRATIONS_ENTITY_TYPE,
  MERCHELLO_SETTINGS_ORDERS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

describe("MerchelloStoreSettingsTreeDataSource", () => {
  beforeEach(() => {
    mockPermissions = null;
  });

  it("returns all 6 Store Settings child areas with unique entity types and root ancestors", async () => {
    const ds = new MerchelloStoreSettingsTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);
    const items = result.data!.items;

    expect(items).toHaveLength(6);
    expect(new Set(items.map((i) => i.entityType)).size).toBe(6);
    expect(items.map((i) => i.entityType)).toContain(MERCHELLO_SETTINGS_GENERAL_ENTITY_TYPE);
    expect(items.map((i) => i.entityType)).toContain(MERCHELLO_SETTINGS_ORDERS_ENTITY_TYPE);
    expect(items.map((i) => i.entityType)).toContain(MERCHELLO_SETTINGS_CHECKOUT_ENTITY_TYPE);
    expect(items.map((i) => i.entityType)).toContain(MERCHELLO_SETTINGS_INTEGRATIONS_ENTITY_TYPE);

    for (const item of items) {
      expect(item.parent).toEqual({ unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE });
      expect(item.ancestors).toEqual([{ unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE }]);
      expect(item.name.startsWith("#")).toBe(true);
    }
  });

  it("returns empty items when user lacks settingsRead permission", async () => {
    mockPermissions = new Set(["Merchello.Catalog.Read"]);
    const ds = new MerchelloStoreSettingsTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);

    expect(result.data!.items).toEqual([]);
  });
});
