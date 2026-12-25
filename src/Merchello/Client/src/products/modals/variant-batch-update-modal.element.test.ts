import { beforeEach, describe, expect, it, vi } from "vitest";
import type { ProductVariantDto } from "@products/types/product.types.js";
import { StockConflictError } from "@products/types/stock-conflict-error.js";
import type { VariantBatchEditableField } from "@products/modals/variant-batch-update-modal.token.js";

const updateVariant = vi.fn();

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@api/store-settings.js", () => ({
  isSimpleMode: () => false,
  getCurrencySymbol: () => "$",
  getCurrencyCode: () => "USD",
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    updateVariant: (...args: unknown[]) => updateVariant(...args),
  },
}));

import { MerchelloVariantBatchUpdateModalElement } from "@products/modals/variant-batch-update-modal.element.js";

interface ModalInternals {
  _selectedFields: VariantBatchEditableField[];
  _rowErrors: Record<string, string>;
  _updateVariantField(variantId: string, field: string, value: unknown): void;
  _updateBulkFieldValue(field: VariantBatchEditableField, value: string): void;
  _applyBulkFieldValue(field: VariantBatchEditableField): void;
  _updateWarehouseStockField(variantId: string, warehouseId: string, patch: Record<string, unknown>): void;
  _handleSave(): Promise<void>;
}

const variant = (id: string, stock: number): ProductVariantDto =>
  ({
    id,
    name: id,
    sku: id,
    price: 10,
    costOfGoods: 1,
    warehouseStock: [
      { warehouseId: "wh-1", warehouseName: "Main", stock, reservedStock: 0, reorderPoint: 2, trackStock: true },
    ],
  }) as unknown as ProductVariantDto;

const STALE_STOCK = new StockConflictError("Stock at Main changed", [
  { variantId: "a", warehouseId: "wh-1", expectedStock: 10, liveStock: 6 },
]);

async function openModal(fields: VariantBatchEditableField[]) {
  const element = new MerchelloVariantBatchUpdateModalElement();
  const submit = vi.fn();
  const reject = vi.fn();
  element.modalContext = { submit, reject } as unknown as typeof element.modalContext;
  element.data = { productRootId: "p", variants: [variant("a", 10), variant("b", 5)] };
  document.body.appendChild(element);
  await element.updateComplete;
  const modal = element as unknown as ModalInternals;
  modal._selectedFields = fields;
  return { element, modal, submit, reject };
}

describe("variant batch update modal", () => {
  beforeEach(() => {
    document.body.innerHTML = "";
    vi.clearAllMocks();
    updateVariant.mockResolvedValue({ data: {} });
  });

  it("applies one field to every variant and sends nothing else", async () => {
    const { element, modal, submit } = await openModal(["reorderPoint"]);

    modal._updateBulkFieldValue("reorderPoint", "4");
    modal._applyBulkFieldValue("reorderPoint");
    await modal._handleSave();

    expect(updateVariant.mock.calls).toEqual([
      ["p", "a", { warehouseStock: [{ warehouseId: "wh-1", reorderPoint: 4 }] }],
      ["p", "b", { warehouseStock: [{ warehouseId: "wh-1", reorderPoint: 4 }] }],
    ]);
    expect(submit).toHaveBeenCalledOnce();
    expect(element.value).toEqual({ isSaved: true, updatedCount: 2 });
  });

  it("does not resend the stock of a variant the user did not edit", async () => {
    const { element, modal } = await openModal(["stock"]);

    modal._updateWarehouseStockField("b", "wh-1", { stock: 50 });
    await modal._handleSave();

    expect(updateVariant.mock.calls).toEqual([
      ["p", "b", { warehouseStock: [{ warehouseId: "wh-1", stock: 50, expectedStock: 5 }] }],
    ]);
    expect(element.value).toEqual({ isSaved: true, updatedCount: 1 });
  });

  it("closes without saving when nothing was edited", async () => {
    const { modal, submit, reject } = await openModal(["price"]);

    await modal._handleSave();

    expect(updateVariant).not.toHaveBeenCalled();
    expect(submit).not.toHaveBeenCalled();
    expect(reject).toHaveBeenCalledOnce();
  });

  it("after a refused stock figure, retries only that variant against the live figure", async () => {
    const { element, modal, submit } = await openModal(["stock"]);
    modal._updateBulkFieldValue("stock", "20");
    modal._applyBulkFieldValue("stock");
    updateVariant.mockImplementation((_root: string, id: string) =>
      Promise.resolve(id === "a" ? { error: STALE_STOCK } : { data: {} }),
    );
    await modal._handleSave();
    expect(modal._rowErrors).toEqual({ a: STALE_STOCK.message });
    expect(submit).not.toHaveBeenCalled();

    updateVariant.mockReset().mockResolvedValue({ data: {} });
    await modal._handleSave();

    expect(updateVariant.mock.calls).toEqual([
      ["p", "a", { warehouseStock: [{ warehouseId: "wh-1", stock: 20, expectedStock: 6 }] }],
    ]);
    expect(element.value).toEqual({ isSaved: true, updatedCount: 2 });
  });

  it("still sends the figure the user saw after a save that failed for another reason", async () => {
    const { modal } = await openModal(["sku", "stock"]);
    modal._updateVariantField("a", "sku", "DUP");
    modal._updateWarehouseStockField("a", "wh-1", { stock: 20 });
    updateVariant.mockResolvedValue({ error: new Error("SKU 'DUP' already exists") });
    await modal._handleSave();

    modal._updateVariantField("a", "sku", "OK");
    updateVariant.mockReset().mockResolvedValue({ data: {} });
    await modal._handleSave();

    expect(updateVariant.mock.calls).toEqual([
      ["p", "a", { sku: "OK", warehouseStock: [{ warehouseId: "wh-1", stock: 20, expectedStock: 10 }] }],
    ]);
  });

  it("keeps the user's figure after a refusal even when it equals the loaded figure", async () => {
    const { modal } = await openModal(["stock"]);
    modal._updateBulkFieldValue("stock", "10");
    modal._applyBulkFieldValue("stock");
    updateVariant.mockImplementation((_root: string, id: string) =>
      Promise.resolve(id === "a" ? { error: STALE_STOCK } : { data: {} }),
    );
    await modal._handleSave();

    updateVariant.mockReset().mockResolvedValue({ data: {} });
    await modal._handleSave();

    expect(updateVariant.mock.calls).toEqual([
      ["p", "a", { warehouseStock: [{ warehouseId: "wh-1", stock: 10, expectedStock: 6 }] }],
    ]);
  });
});
