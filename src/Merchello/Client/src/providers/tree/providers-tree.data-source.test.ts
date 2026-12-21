import { beforeEach, describe, expect, it, vi } from "vitest";

let mockIsSimpleMode = false;
let mockPermissions: Set<string> | null = null;

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbControllerBase: class {},
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  getCurrentUserPermissions: () => Promise.resolve({ permissions: [] }),
  hasAnyPermission: (verbs: readonly string[]) =>
    mockPermissions === null || verbs.some((v) => mockPermissions!.has(v)),
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: () =>
    Promise.resolve({
      isSimpleMode: mockIsSimpleMode,
      storeMode: mockIsSimpleMode ? "simple" : "advanced",
    }),
}));

import { MerchelloProvidersTreeDataSource } from "@providers/tree/providers-tree.data-source.js";
import {
  MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE,
  MERCHELLO_PROVIDER_PAYMENTS_ENTITY_TYPE,
  MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE,
  MERCHELLO_PROVIDERS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

describe("MerchelloProvidersTreeDataSource", () => {
  beforeEach(() => {
    mockIsSimpleMode = false;
    mockPermissions = null;
  });

  it("returns all 8 provider categories in Enterprise mode with unique entity types and root ancestors", async () => {
    const ds = new MerchelloProvidersTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);
    const items = result.data!.items;

    expect(items).toHaveLength(8);
    expect(new Set(items.map((i) => i.entityType)).size).toBe(8);
    expect(items.map((i) => i.entityType)).toContain(MERCHELLO_PROVIDER_PAYMENTS_ENTITY_TYPE);
    expect(items.map((i) => i.entityType)).toContain(MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE);
    expect(items.map((i) => i.entityType)).toContain(MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE);
    for (const item of items) {
      expect(item.parent).toEqual({ unique: null, entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE });
      expect(item.ancestors).toEqual([{ unique: null, entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE }]);
      expect(item.name.startsWith("#")).toBe(true);
    }
  });

  it("hides Fulfilment providers in Simple Mode", async () => {
    mockIsSimpleMode = true;
    const ds = new MerchelloProvidersTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);
    const entityTypes = result.data!.items.map((i) => i.entityType);

    expect(entityTypes).toHaveLength(7);
    expect(entityTypes).not.toContain(MERCHELLO_PROVIDER_FULFILMENT_ENTITY_TYPE);
    expect(entityTypes).toContain(MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE);
  });

  it("returns empty items when user lacks settingsRead and providersManage permissions", async () => {
    mockPermissions = new Set(["Merchello.Orders.Read"]);
    const ds = new MerchelloProvidersTreeDataSource({} as never);
    const result = await ds.getRootItems({} as never);

    expect(result.data!.items).toEqual([]);
  });
});
