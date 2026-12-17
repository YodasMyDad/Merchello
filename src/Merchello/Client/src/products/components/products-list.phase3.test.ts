import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import { applyCurrentUserPermissions, resetPermissionsCache } from "@permissions/services/permissions.store.js";
import "@products/components/products-list.element.js";
import type { MerchelloProductsListElement } from "@products/components/products-list.element.js";

async function settle(el: MerchelloProductsListElement): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
  }
}

type SelectLike = HTMLElement & { value: string };

function dispatchSelectChange(el: MerchelloProductsListElement, label: string, nextValue: string): void {
  const select = el.shadowRoot?.querySelector<SelectLike>(`uui-select[label="${label}"]`);
  expect(select).not.toBeNull();
  select!.value = nextValue;
  select!.dispatchEvent(new Event("change", { bubbles: true }));
}

describe("Phase 3: products-list status filter, toolbar layout, and extended sort options", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

  beforeEach(() => {
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: vi.fn(),
        setValidity: vi.fn(),
        checkValidity: () => true,
        reportValidity: () => true,
        validity: {},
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

    applyCurrentUserPermissions({ hasSectionAccess: true, isAdmin: true });
    vi.spyOn(MerchelloApi, "getProductTypes").mockResolvedValue({ data: [] });
    vi.spyOn(MerchelloApi, "getProductCollections").mockResolvedValue({ data: [] });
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

  it("P2-04 & P3-03: dispatches real DOM uui-select change events for status and extended sorts in structured toolbar", async () => {
    const getProducts = vi.spyOn(MerchelloApi, "getProducts").mockResolvedValue({
      data: { items: [], page: 1, pageSize: 50, totalPages: 1, totalItems: 0 },
    });

    const el = document.createElement("merchello-products-list") as MerchelloProductsListElement;
    document.body.appendChild(el);
    await settle(el);

    // Toolbar separates primary Status/Sort controls in .filters-top from secondary filters in .filters-row
    expect(el.shadowRoot?.querySelector(".filters-top .primary-filters uui-select[label='Status']")).not.toBeNull();
    expect(el.shadowRoot?.querySelector(".filters-top .primary-filters uui-select[label='Sort By']")).not.toBeNull();
    expect(el.shadowRoot?.querySelector(".filters-row .filter-dropdowns uui-select[label='Product Type']")).not.toBeNull();

    dispatchSelectChange(el, "Status", "draft");
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ status: "draft", page: 1 }),
    );
    expect(window.location.search).toContain("status=draft");

    dispatchSelectChange(el, "Sort By", "popularity:desc");
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ sortBy: "popularity", sortDir: "desc", status: "draft" }),
    );
    expect(window.location.search).toContain("sortBy=popularity");

    dispatchSelectChange(el, "Sort By", "datecreated:desc");
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ sortBy: "datecreated", sortDir: "desc" }),
    );

    dispatchSelectChange(el, "Sort By", "dateupdated:desc");
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ sortBy: "dateupdated", sortDir: "desc" }),
    );
  });
});
