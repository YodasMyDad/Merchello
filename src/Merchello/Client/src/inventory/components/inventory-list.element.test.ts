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
  isPreOrder: false,
  expectedReleaseDateUtc: null,
  isLowStock: false,
  stockStatus: "In Stock",
  stockStatusCssClass: "in-stock",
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

  it("loads cross-location inventory, applies status/location filters, and switches to movement history", async () => {
    vi.spyOn(MerchelloApi, "getWarehousesList").mockResolvedValue({ data: sampleWarehouses });
    const getInventory = vi.spyOn(MerchelloApi, "getCrossLocationInventory").mockResolvedValue({
      data: {
        items: [sampleItem],
        page: 1,
        pageSize: 25,
        totalItems: 1,
        totalPages: 1,
      },
    });
    const getMovements = vi.spyOn(MerchelloApi, "getCrossLocationInventoryMovements").mockResolvedValue({
      data: {
        items: [
          {
            id: "mov-1",
            productId: "prod-1",
            productName: "Classic Tee - Blue",
            sku: "TEE-BLU",
            warehouseId: "wh-1",
            warehouseName: "Main Warehouse",
            movementType: InventoryMovementType.ManualAdjustment,
            movementTypeLabel: "Manual Adjustment",
            quantityDelta: 5,
            reservedDelta: 0,
            stockBefore: 7,
            stockAfter: 12,
            reservedBefore: 2,
            reservedAfter: 2,
            reason: "Restock received",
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
    expect(el.shadowRoot?.textContent).toContain("TEE-BLU");
    expect(el.shadowRoot?.textContent).toContain("Main Warehouse");

    const access = el as unknown as {
      _handleStatusFilterChange(e: Event): void;
      _handleWarehouseFilterChange(e: Event): void;
      _handleTabSelect(tab: "stock" | "movements"): void;
    };

    access._handleStatusFilterChange({ target: { value: "backordered" } } as unknown as Event);
    await settle(el);
    expect(getInventory).toHaveBeenLastCalledWith(
      expect.objectContaining({ stockStatus: "backordered", page: 1 }),
    );

    access._handleWarehouseFilterChange({ target: { value: "wh-2" } } as unknown as Event);
    await settle(el);
    expect(getInventory).toHaveBeenLastCalledWith(
      expect.objectContaining({ warehouseId: "wh-2", stockStatus: "backordered" }),
    );

    access._handleTabSelect("movements");
    await settle(el);
    expect(getMovements).toHaveBeenCalledWith(
      expect.objectContaining({ page: 1, pageSize: 25 }),
    );
    expect(el.shadowRoot?.textContent).toContain("Restock received");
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

    const access = el as unknown as {
      _showLocationColumn: boolean;
      _canTransfer: boolean;
    };

    expect(access._showLocationColumn).toBe(false);
    expect(access._canTransfer).toBe(false);
  });

  it("submits adjust, set, and transfer stock operations with combined reason notes", async () => {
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

    const access = el as unknown as {
      _openAction(mode: "adjust" | "set" | "transfer", item: WarehouseInventoryItemDto): void;
      _quantityInput: string;
      _reasonPreset: string;
      _customReason: string;
      _transferDestinationId: string;
      _submitAction(): Promise<void>;
    };

    // Adjust +5
    access._openAction("adjust", sampleItem);
    access._quantityInput = "5";
    access._reasonPreset = "Restock received";
    access._customReason = "PO-42";
    await access._submitAction();
    expect(adjustStock).toHaveBeenCalledWith("wh-1", {
      productId: "prod-1",
      adjustment: 5,
      reason: "Restock received: PO-42",
    });

    // Set exact 25
    access._openAction("set", sampleItem);
    access._quantityInput = "25";
    access._reasonPreset = "Stock count correction";
    access._customReason = "";
    await access._submitAction();
    expect(setStock).toHaveBeenCalledWith("wh-1", {
      productId: "prod-1",
      stock: 25,
      reorderPoint: 5,
      reorderQuantity: 20,
      reason: "Stock count correction",
    });

    // Transfer 3 to wh-2
    access._openAction("transfer", sampleItem);
    access._quantityInput = "3";
    access._transferDestinationId = "wh-2";
    access._reasonPreset = "custom";
    access._customReason = "Rebalance";
    await access._submitAction();
    expect(transferStock).toHaveBeenCalledWith({
      productId: "prod-1",
      fromWarehouseId: "wh-1",
      toWarehouseId: "wh-2",
      quantity: 3,
      reason: "Rebalance",
    });
  });
});
