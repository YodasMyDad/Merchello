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

describe("Phase 3: products-list status filter and extended sort options", () => {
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

  it("passes status filter and datecreated, dateupdated, and popularity sorts to MerchelloApi.getProducts", async () => {
    const getProducts = vi.spyOn(MerchelloApi, "getProducts").mockResolvedValue({
      data: { items: [], page: 1, pageSize: 50, totalPages: 1, totalItems: 0 },
    });

    const el = document.createElement("merchello-products-list") as MerchelloProductsListElement;
    document.body.appendChild(el);
    await settle(el);

    const access = el as unknown as {
      _handleStatusFilterChange(e: Event): void;
      _handleSortSelectChange(e: Event): void;
    };

    access._handleStatusFilterChange({ target: { value: "draft" } } as unknown as Event);
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ status: "draft", page: 1 }),
    );
    expect(window.location.search).toContain("status=draft");

    access._handleSortSelectChange({ target: { value: "popularity:desc" } } as unknown as Event);
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ sortBy: "popularity", sortDir: "desc", status: "draft" }),
    );
    expect(window.location.search).toContain("sortBy=popularity");

    access._handleSortSelectChange({ target: { value: "datecreated:desc" } } as unknown as Event);
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ sortBy: "datecreated", sortDir: "desc" }),
    );

    access._handleSortSelectChange({ target: { value: "dateupdated:desc" } } as unknown as Event);
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ sortBy: "dateupdated", sortDir: "desc" }),
    );
  });
});
