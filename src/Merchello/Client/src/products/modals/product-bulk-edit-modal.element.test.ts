import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  BULK_COMPARE_AT_MODES,
  BULK_PRICE_ADJUSTMENT_MODES,
  type BulkEditProductsResultDto,
} from "@products/types/product.types.js";

const bulkEditProductsMock = vi.fn();
const isSimpleModeMock = vi.fn(() => false);

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_MODAL_MANAGER_CONTEXT: "UMB_MODAL_MANAGER_CONTEXT",
    UMB_CONFIRM_MODAL: "UMB_CONFIRM_MODAL",
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
      consumeContext(): void {}
      observe(): void {}
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@api/store-settings.js", () => ({
  isSimpleMode: () => isSimpleModeMock(),
  getCurrencySymbol: () => "$",
  getCurrencyCode: () => "USD",
}));

vi.mock("@shared/components/load-error.element.js", () => ({}));
vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getTaxGroups: vi.fn().mockResolvedValue({ data: [{ id: "tg-1", name: "Standard", taxPercentage: 20 }] }),
    getProductCollections: vi.fn().mockResolvedValue({ data: [{ id: "col-1", name: "Summer" }] }),
    getWarehousesList: vi.fn().mockResolvedValue({ data: [{ id: "wh-1", name: "Main", code: "MAIN" }] }),
    getProductVendors: vi.fn().mockResolvedValue({ data: ["Acme Goods"] }),
    getProductTags: vi.fn().mockResolvedValue({ data: [{ id: "t-1", name: "Featured", slug: "featured", productCount: 2 }] }),
    bulkEditProducts: (...args: unknown[]) => bulkEditProductsMock(...args),
  },
}));

if (typeof HTMLElement !== "undefined") {
  HTMLElement.prototype.attachInternals = function () {
    return {
      setFormValue: () => {},
      setValidity: () => {},
      checkValidity: () => true,
      reportValidity: () => true,
      validity: { valid: true },
      validationMessage: "",
    } as unknown as ElementInternals;
  };
}

import { MerchelloProductBulkEditModalElement } from "@products/modals/product-bulk-edit-modal.element.js";

async function mountModal(productRootIds = ["root-1", "root-2"]): Promise<{
  el: MerchelloProductBulkEditModalElement;
  submitSpy: ReturnType<typeof vi.fn>;
  rejectSpy: ReturnType<typeof vi.fn>;
}> {
  const el = new MerchelloProductBulkEditModalElement();
  const submitSpy = vi.fn();
  const rejectSpy = vi.fn();
  el.modalContext = { submit: submitSpy, reject: rejectSpy } as unknown as typeof el.modalContext;
  el.data = { productRootIds };
  document.body.appendChild(el);
  await new Promise((r) => setTimeout(r, 0));
  await el.updateComplete;
  return { el, submitSpy, rejectSpy };
}

function toggleCheckboxByLabel(el: HTMLElement, labelIncludes: string, checked: boolean): void {
  const checkboxes = Array.from(el.shadowRoot?.querySelectorAll("uui-checkbox") ?? []);
  const target = checkboxes.find((cb) => (cb.getAttribute("label") ?? "").includes(labelIncludes)) as
    | (HTMLElement & { checked: boolean })
    | undefined;
  expect(target, `Expected checkbox with label containing "${labelIncludes}"`).toBeTruthy();
  target!.checked = checked;
  target!.dispatchEvent(new Event("change", { bubbles: true }));
}

function clickFooterButton(el: HTMLElement, labelIncludes: string): void {
  const buttons = Array.from(el.shadowRoot?.querySelectorAll('uui-button[slot="actions"]') ?? []);
  const target = buttons.find((btn) => (btn.getAttribute("label") ?? "").includes(labelIncludes)) as
    | HTMLElement
    | undefined;
  expect(target, `Expected footer button containing "${labelIncludes}"`).toBeTruthy();
  target!.click();
}

describe("Phase 8: product bulk edit modal", () => {
  beforeEach(() => {
    bulkEditProductsMock.mockReset();
    isSimpleModeMock.mockReturnValue(false);
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("validates at least one section, commits typed tags via DOM inputs, and sends canonical payload", async () => {
    const mockResult: BulkEditProductsResultDto = {
      processedRootCount: 2,
      updatedVariantCount: 4,
      skippedCount: 0,
      removedScheduleDateCount: 0,
      errors: [],
    };
    bulkEditProductsMock.mockResolvedValue({ data: mockResult });

    const { el, submitSpy } = await mountModal();

    // Nothing selected -> error banner without API call
    clickFooterButton(el, "Apply Changes");
    await el.updateComplete;
    expect(bulkEditProductsMock).not.toHaveBeenCalled();
    expect(el.shadowRoot?.querySelector(".error-banner")?.textContent).toContain("Select at least one");

    // Enable Status, Vendor, Price, Compare-at, and Tags via DOM checkboxes
    toggleCheckboxByLabel(el, "Change publishing status", true);
    toggleCheckboxByLabel(el, "Update vendor", true);
    toggleCheckboxByLabel(el, "Adjust variant prices", true);
    toggleCheckboxByLabel(el, "Adjust compare-at", true);
    toggleCheckboxByLabel(el, "Add or remove tags", true);
    await el.updateComplete;

    const vendorInput = el.shadowRoot?.querySelector("#bulk-vendor-input") as HTMLInputElement;
    vendorInput.value = "Acme Goods";
    vendorInput.dispatchEvent(new Event("input", { bubbles: true }));

    // Set price mode to Decrease by % and value to 15
    const selects = Array.from(el.shadowRoot?.querySelectorAll("uui-select") ?? []);
    const priceModeSelect = selects.find((s) => s.getAttribute("label") === "Adjustment mode") as HTMLElement & {
      value: string;
    };
    priceModeSelect.value = String(BULK_PRICE_ADJUSTMENT_MODES.decreasePercent);
    priceModeSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    const priceInput = el.shadowRoot?.querySelector('uui-input[label="Value"]') as HTMLElement & { value: string };
    priceInput.value = "15";
    priceInput.dispatchEvent(new Event("input", { bubbles: true }));

    const onSaleSelect = selects.find((s) => s.getAttribute("label") === "On Sale") as HTMLElement & { value: string };
    onSaleSelect.value = "true";
    onSaleSelect.dispatchEvent(new Event("change", { bubbles: true }));

    const addTagsInput = el.shadowRoot?.querySelector("#bulk-add-tags-input") as HTMLInputElement;
    addTagsInput.value = "Summer, Featured";
    addTagsInput.dispatchEvent(new Event("input", { bubbles: true }));

    const removeTagsInput = el.shadowRoot?.querySelector("#bulk-remove-tags-input") as HTMLInputElement;
    removeTagsInput.value = "Clearance";
    removeTagsInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    // Live changes summary preview is visible
    expect(el.shadowRoot?.querySelector(".changes-summary")?.textContent).toContain("Acme Goods");

    clickFooterButton(el, "Apply Changes");
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(bulkEditProductsMock).toHaveBeenCalledWith({
      productRootIds: ["root-1", "root-2"],
      status: 10,
      vendor: "Acme Goods",
      priceAdjustment: { mode: BULK_PRICE_ADJUSTMENT_MODES.decreasePercent, value: 15 },
      compareAtPriceAdjustment: {
        mode: BULK_COMPARE_AT_MODES.setFromCurrentPrice,
        value: null,
        setOnSale: true,
      },
      addTags: ["Summer", "Featured"],
      removeTags: ["Clearance"],
    });
    expect(submitSpy).toHaveBeenCalledTimes(1);
    expect(el.value).toEqual({ isSaved: true, result: mockResult });
  });

  it("rejects blank price, blank compare-at, and blank vendor instead of coercing to 0 or clearing", async () => {
    const { el } = await mountModal();

    // 1. Blank price with Set Fixed MUST NOT submit 0
    toggleCheckboxByLabel(el, "Adjust variant prices", true);
    await el.updateComplete;
    const priceModeSelect = Array.from(el.shadowRoot?.querySelectorAll("uui-select") ?? []).find(
      (s) => s.getAttribute("label") === "Adjustment mode",
    ) as HTMLElement & { value: string };
    priceModeSelect.value = String(BULK_PRICE_ADJUSTMENT_MODES.setFixed);
    priceModeSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    clickFooterButton(el, "Apply Changes");
    await el.updateComplete;
    expect(bulkEditProductsMock).not.toHaveBeenCalled();
    expect(el.shadowRoot?.querySelector(".error-banner")?.textContent).toContain("non-negative price");

    // 2. Blank vendor when Clear vendor is unchecked
    toggleCheckboxByLabel(el, "Adjust variant prices", false);
    toggleCheckboxByLabel(el, "Update vendor", true);
    await el.updateComplete;

    clickFooterButton(el, "Apply Changes");
    await el.updateComplete;
    expect(bulkEditProductsMock).not.toHaveBeenCalled();
    expect(el.shadowRoot?.querySelector(".error-banner")?.textContent).toContain("vendor");

    // 3. Blank compare-at when mode requires a value (also checks IncreaseAmount mode is exposed)
    toggleCheckboxByLabel(el, "Update vendor", false);
    toggleCheckboxByLabel(el, "Adjust compare-at", true);
    await el.updateComplete;

    const compareSelect = el.shadowRoot?.querySelector('uui-select[label="Adjustment mode"]') as HTMLElement & {
      options: Array<{ value: string }>;
      value: string;
    };
    const optionValues = compareSelect.options.map((o) => Number(o.value));
    expect(optionValues).toContain(BULK_COMPARE_AT_MODES.increaseAmount);
    expect(optionValues).toContain(BULK_COMPARE_AT_MODES.decreaseAmount);

    compareSelect.value = String(BULK_COMPARE_AT_MODES.increaseAmount);
    compareSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("already have a compare-at price");

    clickFooterButton(el, "Apply Changes");
    await el.updateComplete;
    expect(bulkEditProductsMock).not.toHaveBeenCalled();
    expect(el.shadowRoot?.querySelector(".error-banner")?.textContent).toContain("compare-at");
  });

  it("requires explicit confirmation before applying $0.00 fixed price or >= 50% decrease", async () => {
    bulkEditProductsMock.mockResolvedValue({
      data: { processedRootCount: 2, updatedVariantCount: 2, skippedCount: 0, errors: [] },
    });

    const { el, submitSpy } = await mountModal();
    toggleCheckboxByLabel(el, "Adjust variant prices", true);
    await el.updateComplete;

    const priceModeSelect = el.shadowRoot?.querySelector('uui-select[label="Adjustment mode"]') as HTMLElement & {
      value: string;
    };
    priceModeSelect.value = String(BULK_PRICE_ADJUSTMENT_MODES.setFixed);
    priceModeSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    const priceInput = el.shadowRoot?.querySelector('uui-input[label="Value"]') as HTMLElement & { value: string };
    priceInput.value = "0";
    priceInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    // First click shows confirmation warning and does NOT call API
    clickFooterButton(el, "Apply Changes");
    await el.updateComplete;
    expect(bulkEditProductsMock).not.toHaveBeenCalled();
    expect(el.shadowRoot?.querySelector(".warning-banner")?.textContent).toContain("Confirm Bulk Price Change");

    // Second explicit confirmation click calls API
    clickFooterButton(el, "Confirm & Apply");
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(bulkEditProductsMock).toHaveBeenCalledTimes(1);
    expect(submitSpy).toHaveBeenCalledTimes(1);
  });

  it("keeps modal open in Results view when API reports skipped products or errors", async () => {
    const partialResult: BulkEditProductsResultDto = {
      processedRootCount: 1,
      updatedVariantCount: 2,
      skippedCount: 1,
      removedScheduleDateCount: 0,
      errors: ["Widget B: Warehouse cannot be unassigned while stock is reserved."],
    };
    bulkEditProductsMock.mockResolvedValue({ data: partialResult });

    const { el, submitSpy } = await mountModal();
    toggleCheckboxByLabel(el, "Change publishing status", true);
    await el.updateComplete;

    clickFooterButton(el, "Apply Changes");
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // Must NOT auto-close so merchant sees the failed product error
    expect(submitSpy).not.toHaveBeenCalled();
    expect(el.shadowRoot?.textContent).toContain("Bulk edit completed with warnings");
    expect(el.shadowRoot?.textContent).toContain("Widget B: Warehouse cannot be unassigned");

    // Clicking Done submits modal with result so products list refreshes
    clickFooterButton(el, "Done");
    expect(submitSpy).toHaveBeenCalledTimes(1);
    expect(el.value).toEqual({ isSaved: true, result: partialResult });
  });

  it("hides warehouse section in Simple Mode and uses Queue for removal label on Remove tags", async () => {
    isSimpleModeMock.mockReturnValue(true);

    const { el } = await mountModal(["root-1"]);
    expect(el.shadowRoot?.textContent).not.toContain("Add or remove warehouses");

    toggleCheckboxByLabel(el, "Add or remove tags", true);
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Queue for removal");
  });
});
