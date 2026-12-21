import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import "@collections/components/collections-workspace.element.js";
import "@collections/components/collection-rules-builder.element.js";
import "@collections/components/collection-detail.element.js";
import type { MerchelloCollectionsWorkspaceElement } from "@collections/components/collections-workspace.element.js";
import type {
  CollectionRulesChangedDetail,
  MerchelloCollectionRulesBuilderElement,
} from "@collections/components/collection-rules-builder.element.js";
import type { MerchelloCollectionDetailElement } from "@collections/components/collection-detail.element.js";
import type { ProductCollectionDetailDto, ProductCollectionDto } from "@products/types/product.types.js";

async function settle(el: { updateComplete: Promise<boolean> }): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
  }
}

describe("Phase 9: Rich & Automated Collections backoffice components", () => {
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
    vi.spyOn(MerchelloApi, "getSettings").mockResolvedValue({
      data: { currencySymbol: "$", currencyCode: "USD" } as never,
    });
    vi.spyOn(MerchelloApi, "getProductTypes").mockResolvedValue({
      data: [{ id: "pt-1", name: "Apparel", alias: "apparel" }],
    });
    vi.spyOn(MerchelloApi, "getProductVendors").mockResolvedValue({ data: ["Acme Knitwear"] });
    vi.spyOn(MerchelloApi, "getProductTags").mockResolvedValue({
      data: [{ id: "t-1", name: "Winter", normalizedName: "winter", productCount: 4 }],
    });
    vi.spyOn(MerchelloApi, "getConfiguredLanguages").mockResolvedValue({
      data: {
        isMultiLanguage: false,
        defaultCulture: "en-US",
        languages: [{ isoCode: "en-US", cultureName: "English (United States)", isDefault: true }],
      },
    });
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetPermissionsCache();
    document.body.innerHTML = "";
  });

  it("collections workspace lists Manual and Automated collections and filters by type and search", async () => {
    const collections: ProductCollectionDto[] = [
      {
        id: "col-manual",
        name: "Curated Lookbook",
        slug: "curated-lookbook",
        productCount: 5,
        defaultSortOrder: "Featured",
        collectionType: "Manual",
        ruleCount: 0,
      },
      {
        id: "col-smart",
        name: "On Sale Now",
        slug: "on-sale-now",
        productCount: 12,
        defaultSortOrder: "PriceAsc",
        collectionType: "Automated",
        ruleCount: 2,
      },
    ];
    vi.spyOn(MerchelloApi, "getProductCollections").mockResolvedValue({ data: collections });

    const el = document.createElement("merchello-collections-workspace") as MerchelloCollectionsWorkspaceElement;
    document.body.appendChild(el);
    await settle(el);

    const rows = el.shadowRoot?.querySelectorAll("uui-table-row");
    expect(rows?.length).toBe(2);
    expect(el.shadowRoot?.textContent).toContain("Curated Lookbook");
    expect(el.shadowRoot?.textContent).toContain("On Sale Now");
    expect(el.shadowRoot?.textContent).toContain("/curated-lookbook");

    const access = el as unknown as {
      _typeFilter: "All" | "Manual" | "Automated";
      _searchTerm: string;
    };
    access._typeFilter = "Automated";
    await settle(el);
    expect(el.shadowRoot?.querySelectorAll("uui-table-row").length).toBe(1);
    expect(el.shadowRoot?.textContent).toContain("On Sale Now");
    expect(el.shadowRoot?.textContent).not.toContain("Curated Lookbook");

    access._typeFilter = "All";
    access._searchTerm = "lookbook";
    await settle(el);
    expect(el.shadowRoot?.querySelectorAll("uui-table-row").length).toBe(1);
    expect(el.shadowRoot?.textContent).toContain("Curated Lookbook");
  });

  it("collection rules builder emits changes and previews matching products", async () => {
    const previewSpy = vi.spyOn(MerchelloApi, "previewSmartCollectionRules").mockResolvedValue({
      data: {
        matchingCount: 2,
        validationErrors: [],
        sampleProducts: [
          {
            productRootId: "p-1",
            rootName: "Merino Hoodie",
            minPrice: 79,
            maxPrice: 89,
            formattedPriceRange: "$79.00 - $89.00",
            status: 10,
            statusLabel: "Active",
            statusCssClass: "active",
            onSale: true,
            inStock: true,
            variantCount: 2,
            sortOrder: 0,
            isAutomatic: true,
          },
        ],
      },
    });

    const el = document.createElement("merchello-collection-rules-builder") as MerchelloCollectionRulesBuilderElement;
    el.ruleMatchMode = "All";
    el.rules = [{ field: "OnSale", operator: "Equals", value: "true" }];

    const received: CollectionRulesChangedDetail[] = [];
    el.addEventListener("rules-change", (e) => {
      received.push((e as CustomEvent<CollectionRulesChangedDetail>).detail);
    });

    document.body.appendChild(el);
    await settle(el);

    const access = el as unknown as {
      _handleAddRule(): void;
      _handlePreview(): Promise<void>;
    };

    access._handleAddRule();
    expect(received).toHaveLength(1);
    expect(received[0].rules).toHaveLength(2);

    await access._handlePreview();
    await settle(el);

    expect(previewSpy).toHaveBeenCalledWith({
      ruleMatchMode: "All",
      rules: [{ field: "OnSale", operator: "Equals", value: "true" }],
      maxSampleItems: 12,
    });
    expect(el.shadowRoot?.textContent).toContain("Merino Hoodie");
  });

  it("collection detail workspace loads collection, moves Featured products, and saves updates", async () => {
    const detailDto: ProductCollectionDetailDto = {
      id: "col-1",
      name: "Curated Lookbook",
      slug: "curated-lookbook",
      description: "Editor picks",
      defaultSortOrder: "Featured",
      collectionType: "Manual",
      ruleMatchMode: "All",
      rules: [],
      noIndex: false,
      productCount: 2,
    };

    vi.spyOn(MerchelloApi, "getProductCollectionDetail").mockResolvedValue({ data: detailDto });
    vi.spyOn(MerchelloApi, "getCollectionProducts").mockResolvedValue({
      data: {
        items: [
          {
            productRootId: "root-a",
            rootName: "Alpha Cap",
            minPrice: 25,
            maxPrice: 25,
            formattedPriceRange: "$25.00",
            status: 10,
            statusLabel: "Active",
            statusCssClass: "active",
            onSale: false,
            inStock: true,
            variantCount: 1,
            sortOrder: 0,
            isAutomatic: false,
          },
          {
            productRootId: "root-b",
            rootName: "Beta Jacket",
            minPrice: 120,
            maxPrice: 120,
            formattedPriceRange: "$120.00",
            status: 10,
            statusLabel: "Active",
            statusCssClass: "active",
            onSale: false,
            inStock: true,
            variantCount: 2,
            sortOrder: 1,
            isAutomatic: false,
          },
        ],
        pageIndex: 1,
        totalItems: 2,
        totalPages: 1,
        hasPreviousPage: false,
        hasNextPage: false,
      },
    });
    const reorderSpy = vi.spyOn(MerchelloApi, "reorderCollectionProducts").mockResolvedValue({ data: undefined });
    const updateSpy = vi.spyOn(MerchelloApi, "updateProductCollection").mockResolvedValue({
      data: { ...detailDto, name: "Curated Lookbook 2026" },
    });

    const el = document.createElement("merchello-collection-detail") as MerchelloCollectionDetailElement;
    document.body.appendChild(el);
    await settle(el);

    const access = el as unknown as {
      _collection: ProductCollectionDetailDto | undefined;
      _isNew: boolean;
      _form: { name: string };
      _hydrateForm(detail: ProductCollectionDetailDto): void;
      _loadCollectionProducts(collectionId: string): Promise<void>;
      _moveProduct(index: number, delta: -1 | 1): void;
      _handleSave(): Promise<void>;
    };

    access._collection = detailDto;
    access._isNew = false;
    access._hydrateForm(detailDto);
    await access._loadCollectionProducts("col-1");
    await settle(el);

    expect(el.shadowRoot?.textContent).toContain("Alpha Cap");
    expect(el.shadowRoot?.textContent).toContain("Beta Jacket");

    access._moveProduct(0, 1);
    await new Promise((r) => setTimeout(r, 260));
    await settle(el);
    expect(reorderSpy).toHaveBeenCalledWith("col-1", ["root-b", "root-a"]);

    access._form = { ...access._form, name: "Curated Lookbook 2026" };
    await access._handleSave();
    await settle(el);
    expect(updateSpy).toHaveBeenCalledWith(
      "col-1",
      expect.objectContaining({
        name: "Curated Lookbook 2026",
        slug: "curated-lookbook",
        defaultSortOrder: "Featured",
        collectionType: "Manual",
      }),
    );
  });
});
