import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import * as storeSettingsModule from "@api/store-settings.js";
import "@products/components/variant-stock-display.element.js";
import type {
  MerchelloVariantStockDisplayElement,
  StockSettingsChangeDetail,
} from "@products/components/variant-stock-display.element.js";

describe("Phase 8: variant-stock-display backorder controls", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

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

    vi.stubGlobal(
      "ResizeObserver",
      class {
        observe(): void {}
        unobserve(): void {}
        disconnect(): void {}
      },
    );

    vi.spyOn(storeSettingsModule, "subscribeStoreSettings").mockReturnValue(() => {});
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("emits allowBackorder and backorderLimit changes in Simple Mode", async () => {
    vi.spyOn(storeSettingsModule, "isSimpleMode").mockReturnValue(true);

    const el = document.createElement(
      "merchello-variant-stock-display",
    ) as MerchelloVariantStockDisplayElement;
    el.warehouseStock = [
      {
        warehouseId: "wh-1",
        warehouseName: "Primary",
        stock: 0,
        reservedStock: 3,
        availableStock: 0,
        reorderPoint: 5,
        reorderQuantity: null,
        trackStock: true,
        allowBackorder: true,
        backorderLimit: 10,
        backorderedQuantity: 3,
        stockStatus: "OutOfStock",
        stockStatusLabel: "Backordered",
        stockStatusCssClass: "warning",
      },
    ];

    const received: StockSettingsChangeDetail[] = [];
    el.addEventListener("stock-settings-change", (e) => {
      received.push((e as CustomEvent<StockSettingsChangeDetail>).detail);
    });

    document.body.appendChild(el);
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("3 backordered");

    const access = el as unknown as {
      _handleAllowBackorderChange(warehouseId: string, allow: boolean): void;
      _handleBackorderLimitChange(warehouseId: string, value: string): void;
    };

    access._handleAllowBackorderChange("wh-1", false);
    access._handleBackorderLimitChange("wh-1", "25");
    access._handleBackorderLimitChange("wh-1", "");

    expect(received).toEqual([
      { warehouseId: "wh-1", allowBackorder: false },
      { warehouseId: "wh-1", backorderLimit: 25, clearBackorderLimit: false },
      { warehouseId: "wh-1", backorderLimit: null, clearBackorderLimit: true },
    ]);
  });

  it("renders backorder columns and pill in Enterprise multi-warehouse table", async () => {
    vi.spyOn(storeSettingsModule, "isSimpleMode").mockReturnValue(false);

    const el = document.createElement(
      "merchello-variant-stock-display",
    ) as MerchelloVariantStockDisplayElement;
    el.warehouseStock = [
      {
        warehouseId: "wh-1",
        warehouseName: "UK Hub",
        stock: 0,
        reservedStock: 4,
        availableStock: 0,
        reorderPoint: 5,
        reorderQuantity: null,
        trackStock: true,
        allowBackorder: true,
        backorderLimit: 15,
        backorderedQuantity: 4,
        stockStatus: "OutOfStock",
        stockStatusLabel: "Backordered",
        stockStatusCssClass: "warning",
      },
    ];

    document.body.appendChild(el);
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Allow Backorders");
    expect(text).toContain("Backorder Limit");
    expect(text).toContain("4 backordered");
  });
});
