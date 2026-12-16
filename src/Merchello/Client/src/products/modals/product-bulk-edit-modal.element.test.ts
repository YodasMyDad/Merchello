import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  BULK_COMPARE_AT_MODES,
  BULK_PRICE_ADJUSTMENT_MODES,
} from "@products/types/product.types.js";

const bulkEditProductsMock = vi.fn();
const isSimpleModeMock = vi.fn(() => false);

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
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
}));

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

describe("Phase 8: product bulk edit modal", () => {
  beforeEach(() => {
    bulkEditProductsMock.mockReset();
    isSimpleModeMock.mockReturnValue(false);
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("validates at least one section, commits typed tags, and sends only checked sections", async () => {
    bulkEditProductsMock.mockResolvedValue({
      data: {
        updatedProductRootCount: 2,
        updatedVariantCount: 4,
        skippedProductRootCount: 0,
        warnings: [],
      },
    });

    const el = new MerchelloProductBulkEditModalElement();
    const submitSpy = vi.fn();
    el.modalContext = { submit: submitSpy, reject: vi.fn() } as unknown as typeof el.modalContext;
    el.data = { productRootIds: ["root-1", "root-2"] };

    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const access = el as unknown as {
      _editStatus: boolean;
      _status: number;
      _editVendor: boolean;
      _vendorValue: string;
      _clearVendor: boolean;
      _editPrice: boolean;
      _priceMode: number;
      _priceValue: string;
      _editCompareAt: boolean;
      _compareAtMode: number;
      _compareAtOnSale: "unchanged" | "true" | "false";
      _editTags: boolean;
      _addTagInput: string;
      _removeTagInput: string;
      _errorMessage: string | null;
      _handleApply(): Promise<void>;
    };

    // Nothing selected -> error without API call
    await access._handleApply();
    expect(bulkEditProductsMock).not.toHaveBeenCalled();
    expect(access._errorMessage).toBeTruthy();

    // Select status, vendor, price adjustment, compare-at copy, and typed tags
    access._editStatus = true;
    access._status = 10;
    access._editVendor = true;
    access._vendorValue = "Acme Goods";
    access._editPrice = true;
    access._priceMode = BULK_PRICE_ADJUSTMENT_MODES.decreasePercent;
    access._priceValue = "15";
    access._editCompareAt = true;
    access._compareAtMode = BULK_COMPARE_AT_MODES.setFromCurrentPrice;
    access._compareAtOnSale = "true";
    access._editTags = true;
    access._addTagInput = "Summer, Featured";
    access._removeTagInput = "Clearance";

    await access._handleApply();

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
  });

  it("hides warehouse section in Simple Mode", async () => {
    isSimpleModeMock.mockReturnValue(true);

    const el = new MerchelloProductBulkEditModalElement();
    el.data = { productRootIds: ["root-1"] };

    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).not.toContain("Add or remove warehouses");
  });
});
