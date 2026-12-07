import { beforeEach, describe, expect, it, vi } from "vitest";

let mockIsSimpleMode = true;
let mockPermissions: Set<string> | null = null; // null = grant all (admin)

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbControllerBase: class {},
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  getCurrentUserPermissions: () =>
    Promise.resolve({
      hasSectionAccess: true,
      isAdmin: mockPermissions === null,
      enforcementMode: "Enforce",
      permissions: mockPermissions ? [...mockPermissions] : [],
      canRefund: mockPermissions === null || mockPermissions.has("Merchello.Payments.Refund"),
      isRefundUnlimited: true,
      maxRefundAmount: null,
      enforceRefundCapPerInvoice: false,
      storeCurrencyCode: "GBP",
      storeCurrencySymbol: "£",
    }),
  hasPermission: (verb: string) =>
    mockPermissions === null || mockPermissions.has(verb),
  hasAnyPermission: (verbs: readonly string[]) =>
    mockPermissions === null || verbs.some((v) => mockPermissions!.has(v)),
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: () =>
    Promise.resolve({
      currencyCode: "GBP",
      currencySymbol: "£",
      storeMode: mockIsSimpleMode ? "simple" : "advanced",
      isSimpleMode: mockIsSimpleMode,
      setupCompleted: true,
      invoiceNumberPrefix: "INV-",
      lowStockThreshold: 10,
      discountCodeLength: 8,
      defaultDiscountPriority: 1000,
      defaultPaginationPageSize: 50,
      refundQuickAmountPercentages: [50],
    }),
}));

import { MerchelloTreeDataSource } from "@tree/services/tree-data-source.js";
import {
  MERCHELLO_ORDERS_ENTITY_TYPE,
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
  MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE,
  MERCHELLO_ROOT_ENTITY_TYPE,
  MERCHELLO_SHIPPING_ENTITY_TYPE,
  MERCHELLO_SUPPLIERS_ENTITY_TYPE,
  MERCHELLO_WAREHOUSES_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

describe("tree data source", () => {
  beforeEach(() => {
    mockIsSimpleMode = true;
    mockPermissions = null;
  });
  it("adds Import & Export as a top-level root item", async () => {
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getRootItems({} as never);

    const item = result.data?.items.find((entry) => entry.unique === "import-export");
    expect(item).toBeDefined();
    expect(item?.name).toBe("Import & Export");
    expect(item?.entityType).toBe(MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE);
  });

  it("root items have empty ancestors array", async () => {
    const dataSource = new MerchelloTreeDataSource({} as never);
    const result = await dataSource.getRootItems({} as never);

    for (const item of result.data!.items) {
      expect(item.ancestors).toEqual([]);
    }
  });

  it("child items under Orders have correct ancestors", async () => {
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getChildrenOf({
      parent: { unique: "orders", entityType: MERCHELLO_ORDERS_ENTITY_TYPE },
    } as never);

    for (const child of result.data!.items) {
      expect(child.ancestors).toEqual([
        { entityType: MERCHELLO_ROOT_ENTITY_TYPE, unique: null },
        { entityType: MERCHELLO_ORDERS_ENTITY_TYPE, unique: "orders" },
      ]);
    }
  });

  it("child items under Products have correct ancestors", async () => {
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getChildrenOf({
      parent: { unique: "products", entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE },
    } as never);

    for (const child of result.data!.items) {
      expect(child.ancestors).toEqual([
        { entityType: MERCHELLO_ROOT_ENTITY_TYPE, unique: null },
        { entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE, unique: "products" },
      ]);
    }
  });

  it("getAncestorsOf returns parent for child items", async () => {
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getAncestorsOf({
      treeItem: { unique: "outstanding", entityType: "merchello-outstanding" },
    } as never);

    expect(result.data).toHaveLength(1);
    expect(result.data![0].entityType).toBe(MERCHELLO_ORDERS_ENTITY_TYPE);
    expect(result.data![0].unique).toBe("orders");
  });

  it("getAncestorsOf returns empty for root items", async () => {
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getAncestorsOf({
      treeItem: { unique: "orders", entityType: MERCHELLO_ORDERS_ENTITY_TYPE },
    } as never);

    expect(result.data).toEqual([]);
  });

  it("shows Shipping and hides Warehouses and Suppliers in Simple Mode", async () => {
    mockIsSimpleMode = true;
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getRootItems({} as never);
    const entityTypes = result.data!.items.map((item) => item.entityType);

    expect(entityTypes).toContain(MERCHELLO_SHIPPING_ENTITY_TYPE);
    expect(entityTypes).not.toContain(MERCHELLO_WAREHOUSES_ENTITY_TYPE);
    expect(entityTypes).not.toContain(MERCHELLO_SUPPLIERS_ENTITY_TYPE);
  });

  it("shows Warehouses and Suppliers and hides Shipping in Advanced Mode", async () => {
    mockIsSimpleMode = false;
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getRootItems({} as never);
    const entityTypes = result.data!.items.map((item) => item.entityType);

    expect(entityTypes).toContain(MERCHELLO_WAREHOUSES_ENTITY_TYPE);
    expect(entityTypes).toContain(MERCHELLO_SUPPLIERS_ENTITY_TYPE);
    expect(entityTypes).not.toContain(MERCHELLO_SHIPPING_ENTITY_TYPE);
  });

  it("filters root items and Products.hasChildren based on user permissions", async () => {
    mockPermissions = new Set(["Merchello.Catalog.Read"]);
    const dataSource = new MerchelloTreeDataSource({} as never);

    const rootResult = await dataSource.getRootItems({} as never);
    const items = rootResult.data!.items;
    const entityTypes = items.map((item) => item.entityType);

    expect(entityTypes).toContain(MERCHELLO_PRODUCTS_ENTITY_TYPE);
    expect(entityTypes).toContain(MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE);
    expect(entityTypes).not.toContain(MERCHELLO_ORDERS_ENTITY_TYPE);
    expect(entityTypes).not.toContain(MERCHELLO_SHIPPING_ENTITY_TYPE);

    const productsNode = items.find((item) => item.unique === "products");
    expect(productsNode?.hasChildren).toBe(false);

    const productChildren = await dataSource.getChildrenOf({
      parent: { unique: "products", entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE },
    } as never);
    expect(productChildren.data!.items).toEqual([]);
  });
});
