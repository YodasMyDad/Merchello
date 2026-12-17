import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import "@products/components/products-list.element.js";
import type { MerchelloProductsListElement } from "@products/components/products-list.element.js";
import type { ProductListItemDto } from "@products/types/product.types.js";

async function settle(el: MerchelloProductsListElement): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
  }
}

function makeProduct(id: string, rootId: string, name: string): ProductListItemDto {
  return {
    id,
    productRootId: rootId,
    rootName: name,
    sku: `SKU-${id}`,
    price: 10,
    minPrice: 10,
    maxPrice: 10,
    variantCount: 1,
    purchaseable: true,
    isDigitalProduct: false,
    productTypeName: "Goods",
    stockStatus: "InStock",
    stockStatusLabel: "In Stock",
    stockStatusCssClass: "in-stock",
  } as unknown as ProductListItemDto;
}

describe("Phase 8: products-list vendor/tag filtering and cross-page selection", () => {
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
    vi.spyOn(MerchelloApi, "getProductTypes").mockResolvedValue({ data: [] });
    vi.spyOn(MerchelloApi, "getProductCollections").mockResolvedValue({ data: [] });
    vi.spyOn(MerchelloApi, "getProductVendors").mockResolvedValue({ data: ["Acme Goods", "Nordic Craft"] });
    vi.spyOn(MerchelloApi, "getProductTags").mockResolvedValue({
      data: [{ id: "t-1", name: "Winter", normalizedName: "winter", productCount: 3 }],
    });
    vi.spyOn(MerchelloApi, "getSettings").mockResolvedValue({
      data: { currencyCode: "USD", currencySymbol: "$", defaultPaginationPageSize: 50 } as never,
    });
    window.history.replaceState(null, "", "/");
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetPermissionsCache();
    document.body.innerHTML = "";
    window.history.replaceState(null, "", "/");
  });

  it("loads vendors and tags, passes vendor and tag filters via DOM selects, and preserves out-of-list URL filters", async () => {
    window.history.replaceState(null, "", "/?vendor=Rare+Vendor&tag=ArchiveOnly");

    const getProducts = vi.spyOn(MerchelloApi, "getProducts").mockResolvedValue({
      data: { items: [], page: 1, pageSize: 50, totalPages: 1, totalItems: 0 },
    });

    const el = document.createElement("merchello-products-list") as MerchelloProductsListElement;
    document.body.appendChild(el);
    await settle(el);

    // URL filters outside top 100 must remain selectable & visible in dropdown options (P2-04)
    const vendorSelect = el.shadowRoot?.querySelector('uui-select[label="Vendor"]') as HTMLElement & {
      options: Array<{ value: string; selected?: boolean }>;
      value: string;
    };
    const tagSelect = el.shadowRoot?.querySelector('uui-select[label="Tags"]') as HTMLElement & {
      options: Array<{ value: string; selected?: boolean }>;
      value: string;
    };
    expect(vendorSelect.options.some((o) => o.value === "Rare Vendor" && o.selected)).toBe(true);
    expect(tagSelect.options.some((o) => o.value === "ArchiveOnly" && o.selected)).toBe(true);

    vendorSelect.value = "Acme Goods";
    vendorSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ vendor: "Acme Goods", page: 1 }),
    );
    expect(window.location.search).toContain("vendor=Acme+Goods");

    tagSelect.value = "Winter";
    tagSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ vendor: "Acme Goods", tag: "Winter", page: 1 }),
    );
    expect(window.location.search).toContain("tag=Winter");
  });

  it("preserves cross-page selection across pagination and renders Clear selection pill", async () => {
    const page1Item = makeProduct("v-1", "root-1", "Alpha");
    const page2Item = makeProduct("v-2", "root-2", "Beta");

    vi.spyOn(MerchelloApi, "getProducts").mockImplementation(async (params) => ({
      data: {
        items: params?.page === 2 ? [page2Item] : [page1Item],
        page: params?.page ?? 1,
        pageSize: 1,
        totalPages: 2,
        totalItems: 2,
      },
    }));

    const el = document.createElement("merchello-products-list") as MerchelloProductsListElement;
    document.body.appendChild(el);
    await settle(el);

    // Select item on page 1
    const table = el.shadowRoot?.querySelector("merchello-product-table") as HTMLElement;
    table.dispatchEvent(
      new CustomEvent("selection-change", { detail: { selectedIds: ["v-1"] }, bubbles: true }),
    );
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".selection-count")?.textContent).toContain("1 selected");

    // Navigate to page 2 -> page 1 selection MUST be preserved!
    const pagination = el.shadowRoot?.querySelector("merchello-pagination") as HTMLElement;
    pagination.dispatchEvent(new CustomEvent("page-change", { detail: { page: 2 }, bubbles: true }));
    await settle(el);

    expect(el.shadowRoot?.querySelector(".selection-count")?.textContent).toContain("1 selected");

    // Clear selection button clears selected IDs
    const clearBtn = el.shadowRoot?.querySelector('uui-button[label="Clear selection"]') as HTMLElement;
    clearBtn.dispatchEvent(new MouseEvent("click", { bubbles: true, composed: true }));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".selection-summary")).toBeNull();
  });

  it("shows bulk edit limit badge when more than 200 products are selected", async () => {
    const page1Item = makeProduct("v-1", "root-1", "Alpha");
    vi.spyOn(MerchelloApi, "getProducts").mockResolvedValue({
      data: { items: [page1Item], page: 1, pageSize: 50, totalPages: 1, totalItems: 1 },
    });

    const el = document.createElement("merchello-products-list") as MerchelloProductsListElement;
    document.body.appendChild(el);
    await settle(el);

    const ids = Array.from({ length: 201 }, (_, i) => `root-${i + 1}`);
    const table = el.shadowRoot?.querySelector("merchello-product-table") as HTMLElement;
    table.dispatchEvent(new CustomEvent("selection-change", { detail: { selectedIds: ids }, bubbles: true }));
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".selection-limit-note")?.textContent).toContain("Max 200");
  });
});
