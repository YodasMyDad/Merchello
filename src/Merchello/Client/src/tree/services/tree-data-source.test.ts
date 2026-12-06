import { describe, expect, it, vi } from "vitest";

let mockIsSimpleMode = true;

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbControllerBase: class {},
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
  it("adds Import & Export as a child under Products", async () => {
    const dataSource = new MerchelloTreeDataSource({} as never);

    const result = await dataSource.getChildrenOf({
      parent: {
        unique: "products",
        entityType: "merchello-products",
      },
    } as never);

    const child = result.data?.items.find((item) => item.unique === "import-export");
    expect(child).toBeDefined();
    expect(child?.name).toBe("Import & Export");
    expect(child?.entityType).toBe(MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE);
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
});
