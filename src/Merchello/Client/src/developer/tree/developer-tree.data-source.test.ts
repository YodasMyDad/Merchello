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

import { MerchelloDeveloperTreeDataSource } from "@developer/tree/developer-tree.data-source.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  MERCHELLO_API_KEYS_ENTITY_TYPE,
  MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE,
  MERCHELLO_CONFIG_SYNC_ENTITY_TYPE,
  MERCHELLO_DEVELOPER_ENTITY_TYPE,
  MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
  MERCHELLO_WEBHOOKS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

describe("MerchelloDeveloperTreeDataSource", () => {
  beforeEach(() => {
    mockPermissions = null;
  });

  it("returns all 5 developer tool children under Developer root", async () => {
    const ds = new MerchelloDeveloperTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);
    const items = result.data!.items;

    expect(items).toHaveLength(5);
    expect(items.map((i) => i.entityType)).toEqual([
      MERCHELLO_WEBHOOKS_ENTITY_TYPE,
      MERCHELLO_API_KEYS_ENTITY_TYPE,
      MERCHELLO_CONFIG_SYNC_ENTITY_TYPE,
      MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE,
      MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
    ]);
    for (const item of items) {
      expect(item.parent).toEqual({ unique: null, entityType: MERCHELLO_DEVELOPER_ENTITY_TYPE });
      expect(item.ancestors).toEqual([{ unique: null, entityType: MERCHELLO_DEVELOPER_ENTITY_TYPE }]);
      expect(item.name.startsWith("#")).toBe(true);
    }
  });

  it("returns empty items when user lacks settingsRead permission", async () => {
    mockPermissions = new Set([MERCHELLO_PERMISSIONS.ordersRead]);
    const ds = new MerchelloDeveloperTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);

    expect(result.data!.items).toEqual([]);
  });
});
