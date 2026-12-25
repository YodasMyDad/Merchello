import { beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import { applyCurrentUserPermissions, resetPermissionsCache } from "@permissions/services/permissions.store.js";
import { MerchelloProductDetailElement } from "@products/components/product-detail.element.js";
import { MerchelloProductSellingPlansPanelElement } from "@products/components/product-selling-plans-panel.element.js";
import { MerchelloVariantDetailElement } from "@products/components/variant-detail.element.js";
import type { ProductRootDetailDto, ProductVariantDto } from "@products/types/product.types.js";

interface FilterEditorInternals {
  _product: ProductRootDetailDto;
  _variant: ProductVariantDto;
  _assignedFilterIds: string[];
  _originalAssignedFilterIds: string[];
  _saveFilterAssignments(): Promise<Error | null | boolean>;
}

interface CreateInternals {
  _formData: Partial<ProductRootDetailDto>;
  _variantFormData: Partial<ProductVariantDto>;
  _createProduct(): Promise<void>;
}

const product = { id: "p", variants: [{ id: "v" }], productOptions: [] } as unknown as ProductRootDetailDto;

describe("product editor requests", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it.each([
    ["single-variant product", () => new MerchelloProductDetailElement()],
    ["variant page", () => new MerchelloVariantDetailElement()],
  ])("%s: sends only the filters the user added and removed", async (_name, create) => {
    const editor = create() as unknown as FilterEditorInternals;
    editor._product = product;
    editor._variant = product.variants[0];
    editor._originalAssignedFilterIds = ["red", "blue"];
    editor._assignedFilterIds = ["red", "green"];
    const save = vi.spyOn(MerchelloApi, "batchUpdateProductRootFilters").mockResolvedValue({
      data: { filterAssignments: [] } as never,
    });

    await editor._saveFilterAssignments();

    expect(save).toHaveBeenCalledWith("p", {
      addFilterIds: ["green"],
      removeFilterIds: ["blue"],
      variantIds: ["v"],
    });
    expect(editor._originalAssignedFilterIds).toEqual(["red", "green"]);
  });

  it("variant page: reports filters that could not be saved", async () => {
    const editor = new MerchelloVariantDetailElement() as unknown as FilterEditorInternals;
    editor._product = product;
    editor._variant = product.variants[0];
    editor._originalAssignedFilterIds = [];
    editor._assignedFilterIds = ["green"];
    vi.spyOn(MerchelloApi, "batchUpdateProductRootFilters").mockResolvedValue({ error: new Error("Locked") });

    expect(((await editor._saveFilterAssignments()) as Error).message).toBe("Locked");
    expect(editor._originalAssignedFilterIds).toEqual([]);
  });

  it("a new product keeps the status, schedule, address and search texts the user entered", async () => {
    const editor = new MerchelloProductDetailElement() as unknown as CreateInternals;
    const entered = {
      status: 0,
      publishAtUtc: "2026-02-01T00:00:00Z",
      unpublishAtUtc: "2026-03-01T00:00:00Z",
      description: "<p>Text</p>",
      rootUrl: "my-widget",
      pageTitle: "Title",
      metaDescription: "Meta",
      canonicalUrl: "https://shop.example/widget",
      noIndex: true,
      openGraphImage: "image-1",
      viewAlias: "Gallery",
    } as unknown as Partial<ProductRootDetailDto>;
    editor._formData = { rootName: "Widget", ...entered };
    editor._variantFormData = { price: 5 };
    const create = vi.spyOn(MerchelloApi, "createProduct").mockResolvedValue({ error: new Error("stop") });

    await editor._createProduct();

    expect(create.mock.calls[0]![0]).toMatchObject(entered);
  });
});

describe("selling plans panel", () => {
  it("puts the user's edits on top of what a colleague saved, and sends only those edits", async () => {
    vi.restoreAllMocks();
    applyCurrentUserPermissions({ hasSectionAccess: true, isAdmin: true });
    vi.spyOn(MerchelloApi, "getSettings").mockResolvedValue({ data: { currencyCode: "USD" } as never });
    const panel = new MerchelloProductSellingPlansPanelElement();
    const internals = panel as unknown as {
      _data: unknown;
      _selectedIds: string[];
      saveIfDirty(): Promise<unknown>;
    };
    vi.spyOn(panel as unknown as { render(): unknown }, "render").mockReturnValue("");
    vi.spyOn(MerchelloApi, "getProductSellingPlans").mockResolvedValue({
      data: { assignedGroupIds: ["monthly", "colleague"], availableGroups: [] } as never,
    });
    const change = vi.spyOn(MerchelloApi, "changeProductSellingPlans").mockResolvedValue({
      data: { assignedGroupIds: ["colleague", "yearly"], availableGroups: [] } as never,
    });
    panel.productRootId = "p";
    panel.originalGroupIds = ["monthly"];
    panel.selectedGroupIds = ["yearly"];
    document.body.appendChild(panel);
    await vi.waitFor(() => expect(internals._data).toBeTruthy());

    expect(internals._selectedIds).toEqual(["colleague", "yearly"]);

    panel.selectedGroupIds = internals._selectedIds;
    await internals.saveIfDirty();
    expect(change).toHaveBeenCalledWith("p", {
      addSellingPlanGroupIds: ["yearly"],
      removeSellingPlanGroupIds: ["monthly"],
    });

    // The page itself saves next: then there is nothing left to save here
    panel.originalGroupIds = ["yearly", "weekly"];
    panel.selectedGroupIds = ["yearly", "weekly"];
    await panel.updateComplete;
    expect(panel.hasUnsavedChanges).toBe(false);

    panel.remove();
    resetPermissionsCache();
  });
});
