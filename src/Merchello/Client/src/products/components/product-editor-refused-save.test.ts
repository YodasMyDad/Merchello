import { beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloProductDetailElement } from "@products/components/product-detail.element.js";
import { MerchelloVariantDetailElement } from "@products/components/variant-detail.element.js";
import type { ProductRootDetailDto, ProductVariantDto, UpdateVariantDto } from "@products/types/product.types.js";
import { StockConflictError } from "@products/types/stock-conflict-error.js";

const STALE_STOCK = new StockConflictError("Stock at Main changed", [
  { variantId: "v", warehouseId: "wh", expectedStock: 10, liveStock: 6 },
]);
const DUPLICATE_SKU = new Error("SKU 'DUP' already exists");

const variant = (stock = 10): ProductVariantDto =>
  ({
    id: "v",
    name: "Widget",
    sku: "SKU",
    price: 10,
    costOfGoods: 4,
    images: [],
    warehouseStock: [{ warehouseId: "wh", warehouseName: "Main", stock, reservedStock: 0, trackStock: true }],
  }) as unknown as ProductVariantDto;

const edited = (): ProductVariantDto => variant(20);

interface VariantEditorInternals {
  _product: ProductRootDetailDto;
  _variant: ProductVariantDto;
  _formData: ProductVariantDto;
  _errorMessage: string | null;
  _saveVariantData(productId: string, variant: ProductVariantDto): Promise<Error | null>;
  _saveShippingExclusions(): Promise<Error | null>;
  _handleShippingExclusionsChange(e: CustomEvent): void;
}

const requests = (): UpdateVariantDto[] => vi.mocked(MerchelloApi.updateVariant).mock.calls.map((call) => call[2]);

const toggleExpress = new CustomEvent("shipping-exclusions-change", {
  detail: { excludedShippingOptionIds: ["express"], optionId: "express", isExcluded: true },
});

describe("product editor after a refused save", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it.each([
    ["a stock refusal", STALE_STOCK, 6],
    ["another error", DUPLICATE_SKU, 10],
  ])("single-variant product: after %s the next save expects the figure the user was shown", async (_name, error, expected) => {
    const element = new MerchelloProductDetailElement();
    const editor = element as unknown as { _product: ProductRootDetailDto; _variantFormData: ProductVariantDto } & VariantEditorInternals;
    editor._product = { id: "p", variants: [variant()], productOptions: [] } as unknown as ProductRootDetailDto;
    editor._variantFormData = edited();
    vi.spyOn(editor as unknown as { _patchVariantsKeepingEdits(v: ProductVariantDto[]): void }, "_patchVariantsKeepingEdits")
      .mockImplementation((variants) => {
        editor._product = { ...editor._product, variants };
      });
    vi.spyOn(MerchelloApi, "updateVariant").mockResolvedValue({ error });

    await editor._saveVariantData("p", editor._product.variants[0]);
    await editor._saveVariantData("p", editor._product.variants[0]);

    expect(requests()[1].warehouseStock).toEqual([{ warehouseId: "wh", stock: 20, expectedStock: expected }]);
  });

  it("variants grid: after a stock refusal only the refused warehouse expects the live figure", async () => {
    const element = new MerchelloProductDetailElement();
    vi.spyOn(element as unknown as { render(): unknown }, "render").mockReturnValue("");
    document.body.appendChild(element);
    const grid = element as unknown as {
      _product: ProductRootDetailDto;
      _inlineVariantEdits: Record<string, { stockByWarehouse: Record<string, number> }>;
      _patchVariantsKeepingEdits(variants: ProductVariantDto[]): void;
      _saveInlineVariantEdits(notify: boolean): Promise<string | null>;
    };
    const sameName = variant();
    sameName.warehouseStock.push({ ...sameName.warehouseStock[0], warehouseId: "wh-2" });
    grid._product = { id: "p", variants: [sameName], productOptions: [] } as unknown as ProductRootDetailDto;
    grid._inlineVariantEdits = { v: { stockByWarehouse: { wh: 20 } } };
    vi.spyOn(grid, "_patchVariantsKeepingEdits").mockImplementation((variants) => {
      if (variants.length > 0) grid._product = { ...grid._product, variants };
    });
    vi.spyOn(MerchelloApi, "updateVariant").mockResolvedValue({ error: STALE_STOCK });

    await grid._saveInlineVariantEdits(false);
    await grid._saveInlineVariantEdits(false);

    expect(requests()[1].warehouseStock).toEqual([{ warehouseId: "wh", stock: 20, expectedStock: 6 }]);
    expect(grid._product.variants[0].warehouseStock.map((ws) => ws.stock)).toEqual([6, 10]);
    element.remove();
  });

  it("keeps the toggled shipping exclusions when they could not be saved", async () => {
    const element = new MerchelloProductDetailElement();
    const editor = element as unknown as VariantEditorInternals;
    editor._product = { id: "p", variants: [variant()] } as unknown as ProductRootDetailDto;
    const change = vi.spyOn(MerchelloApi, "changeShippingExclusions").mockResolvedValue({ error: new Error("Locked") });
    editor._handleShippingExclusionsChange(toggleExpress);

    expect((await editor._saveShippingExclusions())?.message).toBe("Locked");
    await editor._saveShippingExclusions();

    expect(change.mock.calls[1]).toEqual(change.mock.calls[0]);
    expect(change.mock.calls[1][1].excludeShippingOptionIds).toEqual(["express"]);
  });
});

describe("option order that could not be saved", () => {
  it("shows the error and does not reload the page as saved", async () => {
    vi.restoreAllMocks();
    const option = (id: string, sortOrder: number): unknown => ({ id, name: id, sortOrder, isVariant: true, values: [] });
    const element = new MerchelloProductDetailElement();
    vi.spyOn(element as unknown as { render(): unknown }, "render").mockReturnValue("");
    document.body.appendChild(element);
    const loaded = {
      id: "p",
      rootName: "Widget",
      variants: [variant(), { ...variant(), id: "v2" }],
      productOptions: [option("size", 0), option("colour", 1)],
    } as unknown as ProductRootDetailDto;
    const editor = element as unknown as {
      _product: ProductRootDetailDto;
      _formData: Partial<ProductRootDetailDto>;
      _errorMessage: string | null;
      _updateProduct(): Promise<void>;
    };
    editor._product = loaded;
    editor._formData = { ...loaded, productOptions: [option("colour", 0), option("size", 1)] as never };
    vi.spyOn(MerchelloApi, "updateProduct").mockResolvedValue({ data: loaded });
    const reload = vi.spyOn(MerchelloApi, "getProductDetail").mockResolvedValue({ data: loaded });
    const save = vi.spyOn(MerchelloApi, "saveProductOptions").mockResolvedValue({ error: new Error("Locked") });

    await editor._updateProduct();

    expect(save).toHaveBeenCalledTimes(1);
    expect(editor._errorMessage).toBe("Locked");
    expect(reload).toHaveBeenCalledTimes(1);
    expect(editor._formData.productOptions?.map((o) => o.id)).toEqual(["colour", "size"]);
    element.remove();
  });
});

describe("variant editor after a refused save", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  async function openVariantEditor(): Promise<{ save: () => Promise<void>; editor: VariantEditorInternals }> {
    const element = new MerchelloVariantDetailElement();
    vi.spyOn(element as unknown as { render(): unknown }, "render").mockReturnValue("");
    document.body.appendChild(element);
    await element.updateComplete;
    const editor = element as unknown as VariantEditorInternals & { _handleSave(): Promise<void> };
    editor._product = { id: "p", variants: [variant()], productOptions: [] } as unknown as ProductRootDetailDto;
    editor._variant = variant();
    editor._formData = edited();
    return { save: () => editor._handleSave(), editor };
  }

  it.each([
    ["a stock refusal", STALE_STOCK, 6],
    ["another error", DUPLICATE_SKU, 10],
  ])("after %s the next save expects the figure the user was shown", async (_name, error, expected) => {
    const { save, editor } = await openVariantEditor();
    vi.spyOn(MerchelloApi, "updateVariant").mockResolvedValue({ error });

    await save();
    expect(editor._errorMessage).toBe(error.message);
    await save();

    expect(requests()[1].warehouseStock).toEqual([{ warehouseId: "wh", stock: 20, expectedStock: expected }]);
  });

  it("shows the error and keeps the toggles when shipping exclusions could not be saved", async () => {
    const { save, editor } = await openVariantEditor();
    vi.spyOn(MerchelloApi, "updateVariant").mockResolvedValue({});
    const change = vi.spyOn(MerchelloApi, "changeShippingExclusions").mockResolvedValue({ error: new Error("Locked") });
    editor._handleShippingExclusionsChange(toggleExpress);

    await save();

    expect(editor._errorMessage).toBe("Locked");
    await save();
    expect(change).toHaveBeenCalledTimes(2);
  });
});
