import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import * as storeSettingsModule from "@api/store-settings.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import "@inventory/components/inventory-list.element.js";
import type { MerchelloInventoryListElement } from "@inventory/components/inventory-list.element.js";
import {
  InventoryMovementType,
  type WarehouseInventoryItemDto,
  type WarehouseListDto,
} from "@warehouses/types/warehouses.types.js";

function clickElement(el: Element | null | undefined): void {
  expect(el).toBeTruthy();
  el!.dispatchEvent(new MouseEvent("click", { bubbles: true, composed: true }));
}

async function settle(el: MerchelloInventoryListElement): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
  }
}

const sampleWarehouses: WarehouseListDto[] = [
  {
    id: "wh-1",
    name: "Main Warehouse",
    code: "MAIN",
    supplierName: undefined,
    serviceRegionCount: 1,
    shippingOptionCount: 1,
    dateUpdated: "2026-01-01T00:00:00Z",
  },
  {
    id: "wh-2",
    name: "East Hub",
    code: "EAST",
    supplierName: undefined,
    serviceRegionCount: 1,
    shippingOptionCount: 1,
    dateUpdated: "2026-01-01T00:00:00Z",
  },
];

const sampleItem: WarehouseInventoryItemDto = {
  productId: "prod-1",
  productRootId: "root-1",
  productName: "Classic Tee - Blue",
  sku: "TEE-BLU",
  warehouseId: "wh-1",
  warehouseName: "Main Warehouse",
  stock: 12,
  reservedStock: 2,
  availableStock: 10,
  reorderPoint: 5,
  reorderQuantity: 20,
  trackStock: true,
  allowBackorder: true,
  backorderLimit: 10,
  backorderedQuantity: 0,
  isPreOrder: true,
  expectedReleaseDateUtc: "2027-06-01T00:00:00Z",
  isLowStock: false,
  stockStatus: "In Stock",
  stockStatusLabel: "In Stock",
  stockStatusCssClass: "in-stock",
};

const untrackedItem: WarehouseInventoryItemDto = {
  ...sampleItem,
  productId: "prod-2",
  productRootId: "root-2",
  productName: "Made-to-Order Print",
  sku: "PRINT-01",
  trackStock: false,
  allowBackorder: false,
  isPreOrder: false,
  expectedReleaseDateUtc: null,
  stockStatus: "Untracked",
  stockStatusLabel: "Untracked",
  stockStatusCssClass: "untracked",
};

describe("Phase 8: merchello-inventory-list", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;
  const originalHidePopover = (HTMLElement.prototype as { hidePopover?: () => void }).hidePopover;
  const originalShowPopover = (HTMLElement.prototype as { showPopover?: () => void }).showPopover;

  beforeEach(() => {
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: vi.fn(),
        setValidity: vi.fn(),
        checkValidity: () => true,
        reportValidity: () => true,
        validity: { valid: true },
        validationMessage: "",
      }) as unknown as ElementInternals;
    (HTMLElement.prototype as { hidePopover?: () => void }).hidePopover = () => {};
    (HTMLElement.prototype as { showPopover?: () => void }).showPopover = () => {};

    vi.stubGlobal(
      "ResizeObserver",
      class {
        observe(): void {}
        unobserve(): void {}
        disconnect(): void {}
      },
    );
    vi.stubGlobal(
      "IntersectionObserver",
      class {
        observe(): void {}
        unobserve(): void {}
        disconnect(): void {}
      },
    );
    vi.stubGlobal("SVGAElement", class {});

    applyCurrentUserPermissions({ hasSectionAccess: true, isAdmin: true });
    vi.spyOn(storeSettingsModule, "isSimpleMode").mockReturnValue(false);
    vi.spyOn(storeSettingsModule, "subscribeStoreSettings").mockReturnValue(() => {});
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    (HTMLElement.prototype as { hidePopover?: () => void }).hidePopover = originalHidePopover;
    (HTMLElement.prototype as { showPopover?: () => void }).showPopover = originalShowPopover;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetPermissionsCache();
    document.body.innerHTML = "";
  });

  it("loads inventory, formats UTC pre-order release date without day-shift, hides Adjust on untracked rows, and links movements", async () => {
    vi.spyOn(MerchelloApi, "getWarehousesList").mockResolvedValue({ data: sampleWarehouses });
    const getInventory = vi.spyOn(MerchelloApi, "getCrossLocationInventory").mockResolvedValue({
      data: {
        items: [sampleItem, untrackedItem],
        page: 1,
        pageSize: 25,
        totalItems: 2,
        totalPages: 1,
      },
    });
    const getMovements = vi.spyOn(MerchelloApi, "getCrossLocationInventoryMovements").mockResolvedValue({
      data: {
        items: [
          {
            id: "mov-1",
            productId: "prod-1",
            productRootId: "root-1",
            productName: "Classic Tee - Blue",
            sku: "TEE-BLU",
            warehouseId: "wh-1",
            warehouseName: "Main Warehouse",
            movementType: InventoryMovementType.AllocationReversed,
            movementTypeLabel: "Allocation Reversed",
            quantityDelta: 2,
            reservedDelta: 0,
            stockBefore: 10,
            stockAfter: 12,
            reservedBefore: 2,
            reservedAfter: 2,
            reason: "Return restocked",
            dateCreatedUtc: "2026-06-01T10:00:00Z",
          },
        ],
        page: 1,
        pageSize: 25,
        totalItems: 1,
        totalPages: 1,
      },
    });

    const el = document.createElement("merchello-inventory-list") as MerchelloInventoryListElement;
    document.body.appendChild(el);
    await settle(el);

    expect(getInventory).toHaveBeenCalledWith(
      expect.objectContaining({ stockStatus: "all", page: 1, pageSize: 25 }),
    );
    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("TEE-BLU");
    expect(text).toContain("Main Warehouse");
    // UTC date-only release date must not shift backward to May 31
    expect(text).toContain("2027");
    expect(text).not.toContain("May 31");

    // Tracked row has Adjust button; untracked row renders Enable tracking link instead
    const rows = Array.from(el.shadowRoot?.querySelectorAll("uui-table-row") ?? []);
    expect(rows.length).toBe(2);
    expect(rows[0].querySelector('uui-button[label="Adjust"]')).toBeTruthy();
    expect(rows[1].querySelector('uui-button[label="Adjust"]')).toBeNull();
    expect(rows[1].querySelector("a.enable-tracking-link")?.getAttribute("href")).toContain("root-2");

    // Stock status filter includes both backorder-open and backordered
    const statusSelect = el.shadowRoot?.querySelector('uui-select[label="Stock Status"]') as HTMLElement & {
      options: Array<{ value: string }>;
      value: string;
    };
    const statusValues = statusSelect.options.map((o) => o.value);
    expect(statusValues).toContain("backorder-open");
    expect(statusValues).toContain("backordered");

    statusSelect.value = "backorder-open";
    statusSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await settle(el);
    expect(getInventory).toHaveBeenLastCalledWith(
      expect.objectContaining({ stockStatus: "backorder-open", page: 1 }),
    );

    // Switch to Movement History mode (rendered by top-level workspaceView tab without nested tabs)
    expect(el.shadowRoot?.querySelector("uui-tab-group")).toBeNull();
    el.mode = "movements";
    await settle(el);

    expect(getMovements).toHaveBeenCalledWith(expect.objectContaining({ page: 1, pageSize: 25 }));
    expect(el.shadowRoot?.textContent).toContain("Return restocked");
    expect(el.shadowRoot?.textContent).toContain("Allocation Reversed");
    expect(el.shadowRoot?.querySelector("a.product-link")?.getAttribute("href")).toContain("root-1");

    // Movement type filter exposes return restock movement types (50 & 60)
    const movementSelect = el.shadowRoot?.querySelector('uui-select[label="Movement Type"]') as HTMLElement & {
      options: Array<{ value: string }>;
    };
    const moveValues = movementSelect.options.map((o) => o.value);
    expect(moveValues).toContain(String(InventoryMovementType.AllocationReversed));
    expect(moveValues).toContain(String(InventoryMovementType.AllocationRestoredToReservation));
  });

  it("hides location column and transfer actions in Simple Mode with a single warehouse", async () => {
    vi.spyOn(storeSettingsModule, "isSimpleMode").mockReturnValue(true);
    vi.spyOn(MerchelloApi, "getWarehousesList").mockResolvedValue({ data: [sampleWarehouses[0]] });
    vi.spyOn(MerchelloApi, "getCrossLocationInventory").mockResolvedValue({
      data: {
        items: [sampleItem],
        page: 1,
        pageSize: 25,
        totalItems: 1,
        totalPages: 1,
      },
    });

    const el = document.createElement("merchello-inventory-list") as MerchelloInventoryListElement;
    document.body.appendChild(el);
    await settle(el);

    expect(el.shadowRoot?.textContent).not.toContain("Location");
    expect(el.shadowRoot?.querySelector('uui-button[label="Transfer"]')).toBeNull();
  });

  it("rejects decimal inputs, shows live before/after preview & below-reserved warning, and submits via DOM controls", async () => {
    vi.spyOn(MerchelloApi, "getWarehousesList").mockResolvedValue({ data: sampleWarehouses });
    vi.spyOn(MerchelloApi, "getCrossLocationInventory").mockResolvedValue({
      data: {
        items: [sampleItem],
        page: 1,
        pageSize: 25,
        totalItems: 1,
        totalPages: 1,
      },
    });
    const adjustStock = vi.spyOn(MerchelloApi, "adjustWarehouseStock").mockResolvedValue({ data: undefined });
    const setStock = vi.spyOn(MerchelloApi, "setWarehouseStock").mockResolvedValue({ data: undefined });
    const transferStock = vi.spyOn(MerchelloApi, "transferWarehouseStock").mockResolvedValue({ data: undefined });

    const el = document.createElement("merchello-inventory-list") as MerchelloInventoryListElement;
    document.body.appendChild(el);
    await settle(el);

    // Open Adjust panel via real Adjust button click
    clickElement(el.shadowRoot?.querySelector('uui-button[label="Adjust"]'));
    await el.updateComplete;

    // Decimal input "10.5" must be rejected without calling API
    const qtyInput = el.shadowRoot?.querySelector("#inv-qty") as HTMLElement & { value: string };
    qtyInput.value = "10.5";
    qtyInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    clickElement(el.shadowRoot?.querySelector('uui-button[label="Apply"]'));
    await settle(el);
    expect(adjustStock).not.toHaveBeenCalled();

    // Negative adjustment pushing on-hand (12 - 11 = 1) below reserved (2) shows warning preview
    qtyInput.value = "-11";
    qtyInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".action-preview")?.textContent).toContain("12 → 1");
    expect(el.shadowRoot?.querySelector(".preview-warning")).toBeTruthy();

    // Valid +5 adjustment with note
    qtyInput.value = "5";
    qtyInput.dispatchEvent(new Event("input", { bubbles: true }));
    const noteInput = el.shadowRoot?.querySelector("#inv-reason-note") as HTMLElement & { value: string };
    noteInput.value = "PO-42";
    noteInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    clickElement(el.shadowRoot?.querySelector('uui-button[label="Apply"]'));
    await settle(el);
    expect(adjustStock).toHaveBeenCalledWith("wh-1", {
      productId: "prod-1",
      adjustment: 5,
      reason: "Restock received: PO-42",
    });

    // Switch to Set Exact mode and set 25
    clickElement(el.shadowRoot?.querySelector('uui-button[label="Adjust"]'));
    await el.updateComplete;
    clickElement(el.shadowRoot?.querySelector('uui-button[label="Set Exact"]'));
    await el.updateComplete;
    const setQty = el.shadowRoot?.querySelector("#inv-qty") as HTMLElement & { value: string };
    setQty.value = "25";
    setQty.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    clickElement(el.shadowRoot?.querySelector('uui-button[label="Apply"]'));
    await settle(el);
    expect(setStock).toHaveBeenCalledWith("wh-1", {
      productId: "prod-1",
      stock: 25,
      reorderPoint: 5,
      reorderQuantity: 20,
      reason: "Stock count correction",
    });

    // Open Transfer panel, choose custom reason, submit 3 units to wh-2
    clickElement(el.shadowRoot?.querySelector('uui-button[label="Transfer"]'));
    await el.updateComplete;
    const transferQty = el.shadowRoot?.querySelector("#inv-qty") as HTMLElement & { value: string };
    transferQty.value = "3";
    transferQty.dispatchEvent(new Event("input", { bubbles: true }));
    const reasonSelect = el.shadowRoot?.querySelector("#inv-reason-preset") as HTMLElement & { value: string };
    reasonSelect.value = "custom";
    reasonSelect.dispatchEvent(new Event("change", { bubbles: true }));
    const transferNote = el.shadowRoot?.querySelector("#inv-reason-note") as HTMLElement & { value: string };
    transferNote.value = "Rebalance";
    transferNote.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    clickElement(el.shadowRoot?.querySelector('uui-button[label="Apply"]'));
    await settle(el);
    expect(transferStock).toHaveBeenCalledWith({
      productId: "prod-1",
      fromWarehouseId: "wh-1",
      toWarehouseId: "wh-2",
      quantity: 3,
      reason: "Rebalance",
    });
  });

  it("shows filter-aware empty state with Clear filters button and resets filters cleanly", async () => {
    vi.spyOn(MerchelloApi, "getWarehousesList").mockResolvedValue({ data: sampleWarehouses });
    const getInventory = vi.spyOn(MerchelloApi, "getCrossLocationInventory").mockResolvedValue({
      data: { items: [], page: 1, pageSize: 25, totalItems: 0, totalPages: 0 },
    });

    const el = document.createElement("merchello-inventory-list") as MerchelloInventoryListElement;
    document.body.appendChild(el);
    await settle(el);

    const statusSelect = el.shadowRoot?.querySelector('uui-select[label="Stock Status"]') as HTMLElement & {
      value: string;
    };
    statusSelect.value = "out-of-stock";
    statusSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await settle(el);

    const clearBtn = el.shadowRoot?.querySelector('merchello-empty-state uui-button[label="Clear filters"]');
    expect(clearBtn).toBeTruthy();
    clickElement(clearBtn);
    await settle(el);

    expect(getInventory).toHaveBeenLastCalledWith(
      expect.objectContaining({ stockStatus: "all", page: 1 }),
    );
  });
});
