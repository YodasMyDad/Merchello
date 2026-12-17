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

  it("emits allowBackorder/backorderLimit changes via DOM events, enforces min=1, and uses accessible warning badge", async () => {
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

    // High-contrast badge replaces low-contrast <uui-tag color="warning"> (P2-05)
    expect(el.shadowRoot?.querySelector('uui-tag[color="warning"]')).toBeNull();
    expect(el.shadowRoot?.querySelector(".badge.badge-warning")?.textContent).toContain("3 backordered");

    const limitInput = el.shadowRoot?.querySelector('uui-input[label="Backorder Limit"]') as HTMLElement & {
      value: string;
    };
    expect(limitInput.getAttribute("min")).toBe("1");

    // 0 or non-integer must show inline validation error and NOT emit change
    limitInput.value = "0";
    limitInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".field-error")?.textContent).toContain("1 or greater");
    expect(received).toEqual([]);

    limitInput.value = "2.5";
    limitInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".field-error")).toBeTruthy();
    expect(received).toEqual([]);

    // Valid limit clears error and emits
    limitInput.value = "25";
    limitInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".field-error")).toBeNull();

    // Blank clears limit
    limitInput.value = "";
    limitInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    // Toggle backorders off via DOM event
    const allowToggle = el.shadowRoot?.querySelector('uui-toggle[label="Allow Backorders"]') as HTMLElement & {
      checked: boolean;
    };
    allowToggle.checked = false;
    allowToggle.dispatchEvent(new Event("change", { bubbles: true }));

    expect(received).toEqual([
      { warehouseId: "wh-1", backorderLimit: 25, clearBackorderLimit: false },
      { warehouseId: "wh-1", backorderLimit: null, clearBackorderLimit: true },
      { warehouseId: "wh-1", allowBackorder: false },
    ]);
  });

  it("renders backorder columns with min=1 limit input in Enterprise multi-warehouse table", async () => {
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
    const limitInput = el.shadowRoot?.querySelector('uui-input[label="Backorder limit for UK Hub"]');
    expect(limitInput?.getAttribute("min")).toBe("1");
  });
});
