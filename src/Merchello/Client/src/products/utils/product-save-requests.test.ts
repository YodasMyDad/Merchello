import { describe, expect, it } from "vitest";
import type {
  ProductOptionDto,
  ProductRootDetailDto,
  ProductVariantDto,
  VariantWarehouseStockDto,
} from "@products/types/product.types.js";
import {
  acceptLiveStock,
  buildProductRootChanges,
  buildVariantChanges,
  isScheduleDateRemoved,
  mergeOptionEdits,
} from "@products/utils/product-save-requests.js";
import { StockConflictError } from "@products/types/stock-conflict-error.js";

const stockRow = (overrides: Partial<VariantWarehouseStockDto> = {}): VariantWarehouseStockDto =>
  ({
    warehouseId: "wh-1",
    warehouseName: "Main",
    stock: 10,
    reservedStock: 0,
    availableStock: 10,
    reorderPoint: 2,
    reorderQuantity: 25,
    trackStock: true,
    allowBackorder: false,
    backorderLimit: null,
    ...overrides,
  }) as VariantWarehouseStockDto;

const variant = (overrides: Partial<ProductVariantDto> = {}): ProductVariantDto =>
  ({
    id: "v-1",
    name: "Widget",
    sku: "SKU",
    price: 10,
    costOfGoods: 4,
    onSale: false,
    previousPrice: 12,
    saleStartUtc: null,
    images: [],
    warehouseStock: [stockRow()],
    excludedShippingOptionIds: [],
    ...overrides,
  }) as ProductVariantDto;

const product = (overrides: Partial<ProductRootDetailDto> = {}): ProductRootDetailDto =>
  ({
    id: "p-1",
    rootName: "Widget",
    vendor: "Acme",
    tags: ["a"],
    warehouseIds: ["wh-1"],
    isDigitalProduct: false,
    status: 10,
    publishAtUtc: "2026-01-01T00:00:00Z",
    unpublishAtUtc: null,
    elementProperties: { heading: "Hi" },
    elementTypeAlias: "details",
    stripePriceId: "price_kept",
    variants: [],
    productOptions: [],
    ...overrides,
  }) as unknown as ProductRootDetailDto;

const option = (id: string, valueIds: string[], overrides: Partial<ProductOptionDto> = {}): ProductOptionDto =>
  ({
    id,
    name: id,
    sortOrder: 0,
    isVariant: true,
    values: valueIds.map((v) => ({ id: v, name: v })),
    ...overrides,
  }) as ProductOptionDto;

describe("buildVariantChanges", () => {
  it("returns nothing when nothing was edited", () => {
    expect(buildVariantChanges(variant(), { ...variant() })).toBeUndefined();
  });

  it("does not send stock when only the price was edited", () => {
    expect(buildVariantChanges(variant(), { ...variant(), price: 11 })).toEqual({ price: 11 });
  });

  it("sends an edited stock figure together with the figure it replaces, and no other stock setting", () => {
    const request = buildVariantChanges(variant(), { ...variant(), warehouseStock: [stockRow({ stock: 20 })] });

    expect(request).toEqual({ warehouseStock: [{ warehouseId: "wh-1", stock: 20, expectedStock: 10 }] });
  });

  it("sends only the edited warehouse setting and row", () => {
    const original = variant({ warehouseStock: [stockRow(), stockRow({ warehouseId: "wh-2" })] });
    const request = buildVariantChanges(original, {
      ...original,
      warehouseStock: [stockRow(), stockRow({ warehouseId: "wh-2", reorderPoint: null })],
    });

    expect(request).toEqual({ warehouseStock: [{ warehouseId: "wh-2", reorderPoint: null }] });
  });

  it("clears values with their explicit flags", () => {
    const original = variant({ warehouseStock: [stockRow({ backorderLimit: 5 })] });
    const request = buildVariantChanges(original, {
      ...original,
      previousPrice: null,
      sku: null,
      warehouseStock: [stockRow({ backorderLimit: null })],
    });

    expect(request).toEqual({
      sku: "",
      clearPreviousPrice: true,
      warehouseStock: [{ warehouseId: "wh-1", clearBackorderLimit: true }],
    });
  });
});

describe("buildProductRootChanges", () => {
  const build = (current: Partial<ProductRootDetailDto>, simpleMode = false) => {
    const original = product();
    return buildProductRootChanges(original, { ...original, ...current }, original.elementProperties!, simpleMode);
  };

  it("sends only the title when only the title was edited", () => {
    expect(build({ rootName: "New" })).toEqual({ rootName: "New" });
  });

  it("does not resend the publish date when the product is put back to draft", () => {
    expect(build({ status: 0 })).toEqual({ status: 0 });
  });

  it("sends a cleared address as an empty text, so the server makes a new one", () => {
    const original = product({ rootUrl: "widget" });
    expect(buildProductRootChanges(original, { ...original, rootUrl: "" }, original.elementProperties!, false)).toEqual({
      rootUrl: "",
    });
  });

  it("clears the vendor and dates with their flags", () => {
    expect(build({ vendor: "  ", publishAtUtc: null })).toEqual({ clearVendor: true, clearPublishAtUtc: true });
  });

  it("sends the element values whenever the element type changes", () => {
    expect(build({ elementTypeAlias: "other" })).toEqual({
      elementTypeAlias: "other",
      elementProperties: { heading: "Hi" },
    });
  });

  it("lets the server attach the default location in Simple Mode only when the product has none", () => {
    expect(build({ rootName: "New", warehouseIds: ["wh-9"] }, true)).toEqual({ rootName: "New" });

    const original = product({ warehouseIds: [] });
    expect(buildProductRootChanges(original, original, original.elementProperties!, true)).toEqual({
      isDigitalProduct: false,
    });
  });
});

describe("acceptLiveStock", () => {
  const twoMains = (a: number, b: number): ProductVariantDto =>
    variant({ warehouseStock: [stockRow({ warehouseId: "a", stock: a }), stockRow({ warehouseId: "b", stock: b })] });

  /** Plays the server: refuses rows whose live figure moved, naming them by ID, and otherwise saves every row */
  function save(live: Record<string, number>, loaded: ProductVariantDto, form: ProductVariantDto): Error | null {
    const rows = buildVariantChanges(loaded, form)?.warehouseStock ?? [];
    const stockConflicts = rows
      .filter((row) => live[row.warehouseId] !== row.expectedStock && live[row.warehouseId] !== row.stock)
      .map((row) => ({
        variantId: loaded.id,
        warehouseId: row.warehouseId,
        expectedStock: row.expectedStock!,
        liveStock: live[row.warehouseId],
      }));
    if (stockConflicts.length > 0) return new StockConflictError("Stock at Main changed", stockConflicts);
    for (const row of rows) live[row.warehouseId] = row.stock!;
    return null;
  }

  it("does not undo sales at another warehouse with the same name", () => {
    const live = { a: 6, b: 6 };
    const loaded = twoMains(10, 10);
    const form = twoMains(20, 10);

    const error = save(live, loaded, form);
    expect(error).not.toBeNull();
    expect(save(live, acceptLiveStock(loaded, error!), form)).toBeNull();

    expect(live).toEqual({ a: 20, b: 6 });
  });

  it("lets the user confirm two edited warehouses with the same name", () => {
    const live = { a: 6, b: 8 };
    const loaded = twoMains(10, 10);
    const form = twoMains(20, 21);

    const error = save(live, loaded, form);
    expect(save(live, acceptLiveStock(loaded, error!), form)).toBeNull();

    expect(live).toEqual({ a: 20, b: 21 });
  });

  it("keeps the loaded figures when the error names no conflict for this variant", () => {
    const loaded = twoMains(10, 10);
    const other = { variantId: "other", warehouseId: "a", expectedStock: 10, liveStock: 6 };

    expect(acceptLiveStock(loaded, new Error("Stock at Main changed from 10 to 6 while you were editing"))).toBe(loaded);
    expect(acceptLiveStock(loaded, new StockConflictError("Stock changed", [other]))).toBe(loaded);
  });
});

describe("isScheduleDateRemoved", () => {
  it("is true only when a date went away without the user clearing it", () => {
    const withoutDate = product({ publishAtUtc: null });
    expect(isScheduleDateRemoved(product(), { status: 0 }, withoutDate)).toBe(true);
    expect(isScheduleDateRemoved(product(), { clearPublishAtUtc: true }, withoutDate)).toBe(false);
    expect(isScheduleDateRemoved(product(), { status: 0 }, product())).toBe(false);
  });

  it("is true when a date of this save did not stay, also when there was none before", () => {
    const original = product({ publishAtUtc: null });
    const request = { unpublishAtUtc: "2026-02-01T00:00:00Z" };
    expect(isScheduleDateRemoved(original, request, original)).toBe(true);
    expect(isScheduleDateRemoved(original, request, product({ ...original, ...request }))).toBe(false);
  });
});

describe("mergeOptionEdits", () => {
  const size = option("size", ["s", "m"]);
  const colour = option("colour", ["red"]);

  it("keeps values and options that someone else added since the page opened", () => {
    const latest = [option("size", ["s", "m", "xl"]), colour, option("fit", ["slim"])];
    const reordered = [colour, size];

    const merged = mergeOptionEdits(latest, [size, colour], reordered);

    expect(merged.map((o) => [o.id, o.values.map((v) => v.id)])).toEqual([
      ["colour", ["red"]],
      ["size", ["s", "m", "xl"]],
      ["fit", ["slim"]],
    ]);
  });

  it("applies the user's edit to an option without dropping values added elsewhere", () => {
    const latest = [option("size", ["m", "xl"])];
    const edited = option("size", ["s", "m", "new"], { name: "Sizes" });

    const [merged] = mergeOptionEdits(latest, [size], [edited]);

    expect(merged.name).toBe("Sizes");
    expect(merged.values.map((v) => v.id)).toEqual(["m", "new", "xl"]);
  });

  it("removes what the user removed and does not bring back what someone else deleted", () => {
    expect(mergeOptionEdits([size, colour], [size, colour], [size]).map((o) => o.id)).toEqual(["size"]);
    expect(mergeOptionEdits([size], [size, colour], [colour, size]).map((o) => o.id)).toEqual(["size"]);
  });
});
