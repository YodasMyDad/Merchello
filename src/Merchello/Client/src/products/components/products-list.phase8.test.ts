import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import "@products/components/products-list.element.js";
import type { MerchelloProductsListElement } from "@products/components/products-list.element.js";

async function settle(el: MerchelloProductsListElement): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
  }
}

describe("Phase 8: products-list vendor & tag filtering", () => {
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

  it("loads vendors and tags, passes vendor and tag filters to getProducts, and syncs URL params", async () => {
    const getProducts = vi.spyOn(MerchelloApi, "getProducts").mockResolvedValue({
      data: { items: [], page: 1, pageSize: 50, totalPages: 1, totalItems: 0 },
    });

    const el = document.createElement("merchello-products-list") as MerchelloProductsListElement;
    document.body.appendChild(el);
    await settle(el);

    const access = el as unknown as {
      _handleVendorChange(e: Event): void;
      _handleTagChange(e: Event): void;
    };

    access._handleVendorChange({ target: { value: "Acme Goods" } } as unknown as Event);
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ vendor: "Acme Goods", page: 1 }),
    );
    expect(window.location.search).toContain("vendor=Acme+Goods");

    access._handleTagChange({ target: { value: "Winter" } } as unknown as Event);
    await settle(el);
    expect(getProducts).toHaveBeenLastCalledWith(
      expect.objectContaining({ vendor: "Acme Goods", tag: "Winter", page: 1 }),
    );
    expect(window.location.search).toContain("tag=Winter");
  });
});
