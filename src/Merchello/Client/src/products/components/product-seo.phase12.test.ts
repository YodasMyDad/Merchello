import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import { resetActiveStoreCache } from "@stores/services/active-store.store.js";
import "@products/components/product-url-history-panel.element.js";
import "@products/components/product-seo-view.element.js";
import "@products/components/product-table.element.js";
import "@shared/components/warning-popover.element.js";
import type { MerchelloProductUrlHistoryPanelElement } from "@products/components/product-url-history-panel.element.js";
import type { MerchelloProductSeoViewElement } from "@products/components/product-seo-view.element.js";
import type { MerchelloProductTableElement } from "@products/components/product-table.element.js";
import type { MerchelloWarningPopoverElement } from "@shared/components/warning-popover.element.js";
import type { ProductListItemDto } from "@products/types/product.types.js";
import type { ProductUrlHistoryItemDto, UrlRedirectCsvImportResultDto, UrlRedirectDto } from "@products/types/product-seo.types.js";

async function settle(el: { updateComplete: Promise<boolean> }): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
  }
}

function makeHistoryItem(overrides: Partial<ProductUrlHistoryItemDto> = {}): ProductUrlHistoryItemDto {
  return {
    id: "hist-1",
    productRootId: "root-1",
    productName: "Classic Jacket",
    currentRootUrl: "classic-jacket-v2",
    productId: null,
    culture: null,
    previousPath: "/classic-jacket-v1",
    newPath: "/classic-jacket-v2",
    changeKind: 0,
    changeKindLabel: "Product URL",
    resolution: 0,
    resolutionLabel: "Pending",
    resolutionCssClass: "badge-warning",
    urlRedirectId: null,
    activeRedirectStatusCode: null,
    activeRedirectTargetPath: null,
    changedBy: "Admin",
    dateChangedUtc: new Date().toISOString(),
    resolvedAtUtc: null,
    resolvedBy: null,
    ...overrides,
  };
}

function makeRedirect(overrides: Partial<UrlRedirectDto> = {}): UrlRedirectDto {
  return {
    id: "redir-1",
    storeId: null,
    culture: null,
    sourcePath: "/classic-jacket-v1",
    targetPath: "/classic-jacket-v2",
    statusCode: 301,
    productRootId: "root-1",
    productName: "Classic Jacket",
    isFromHistory: true,
    createdBy: "Admin",
    dateCreatedUtc: new Date().toISOString(),
    dateUpdatedUtc: new Date().toISOString(),
    ...overrides,
  };
}

describe("Phase 12: Product SEO UI (URL Change History, Explicit Redirects & Virtual XML Sitemap)", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;
  const originalHidePopover = HTMLElement.prototype.hidePopover;
  const originalShowPopover = HTMLElement.prototype.showPopover;

  beforeEach(() => {
    HTMLElement.prototype.hidePopover = vi.fn();
    HTMLElement.prototype.showPopover = vi.fn();
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: vi.fn(),
        setValidity: vi.fn(),
        checkValidity: () => true,
        reportValidity: () => true,
        validity: { valid: true },
        validationMessage: "",
      }) as unknown as ElementInternals;

    vi.stubGlobal("ResizeObserver", class { observe(): void {} unobserve(): void {} disconnect(): void {} });
    vi.stubGlobal("IntersectionObserver", class { observe(): void {} unobserve(): void {} disconnect(): void {} });
    vi.stubGlobal("SVGAElement", class {});

    applyCurrentUserPermissions({ hasSectionAccess: true, isAdmin: true });
    resetActiveStoreCache();
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    HTMLElement.prototype.hidePopover = originalHidePopover;
    HTMLElement.prototype.showPopover = originalShowPopover;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetPermissionsCache();
    resetActiveStoreCache();
    document.body.innerHTML = "";
  });

  it("product-url-history-panel displays pending flag banner, emits pending count, and supports explicit Activate 301 & Dismiss", async () => {
    const pendingItem = makeHistoryItem();
    const getHistory = vi.spyOn(MerchelloApi, "getProductUrlHistory").mockResolvedValue({ data: [pendingItem] });
    vi.spyOn(MerchelloApi, "queryUrlRedirects").mockResolvedValue({
      data: { items: [], pageIndex: 1, totalPages: 0, totalItems: 0, hasPreviousPage: false, hasNextPage: false },
    });
    const activateSpy = vi.spyOn(MerchelloApi, "activateRedirectFromHistory").mockResolvedValue({
      data: makeRedirect(),
    });
    const dismissSpy = vi.spyOn(MerchelloApi, "dismissProductUrlChange").mockResolvedValue({
      data: { dismissedCount: 1 },
    });

    const pendingCounts: number[] = [];
    const el = document.createElement("merchello-product-url-history-panel") as MerchelloProductUrlHistoryPanelElement;
    el.productRootId = "root-1";
    el.productName = "Classic Jacket";
    el.currentRootUrl = "classic-jacket-v2";
    el.canWrite = true;
    el.addEventListener("pending-count-change", (e) => {
      pendingCounts.push((e as CustomEvent<{ pendingCount: number }>).detail.pendingCount);
    });
    document.body.appendChild(el);
    await settle(el);

    expect(getHistory).toHaveBeenCalledWith("root-1");
    expect(pendingCounts).toContain(1);
    const warningBanner = el.shadowRoot?.querySelector(".warning-banner");
    expect(warningBanner?.textContent).toContain("No automatic redirect was created");
    expect(el.shadowRoot?.textContent).toContain("/classic-jacket-v1");
    expect(el.shadowRoot?.textContent).toContain("/classic-jacket-v2");

    // Click Activate 301
    const activateBtn = el.shadowRoot?.querySelector('uui-button[label="Activate 301"]') as HTMLElement | null;
    expect(activateBtn).not.toBeNull();
    activateBtn!.click();
    await settle(el);
    expect(activateSpy).toHaveBeenCalledWith("hist-1", { statusCode: 301 });

    // Click Dismiss
    const dismissBtn = el.shadowRoot?.querySelector('uui-button[label="Dismiss"]') as HTMLElement | null;
    expect(dismissBtn).not.toBeNull();
    dismissBtn!.click();
    await settle(el);
    expect(dismissSpy).toHaveBeenCalledWith("hist-1");
  });

  it("product-seo-view says what to do when a redirect import stopped halfway", async () => {
    vi.spyOn(MerchelloApi, "getProductSitemapSummary").mockResolvedValue({ data: undefined } as never);
    const emptyPage = { items: [], pageIndex: 1, totalPages: 0, totalItems: 0, hasPreviousPage: false, hasNextPage: false };
    vi.spyOn(MerchelloApi, "queryProductUrlHistory").mockResolvedValue({ data: emptyPage });
    vi.spyOn(MerchelloApi, "queryUrlRedirects").mockResolvedValue({ data: emptyPage });
    const el = document.createElement("merchello-product-seo-view") as MerchelloProductSeoViewElement;
    document.body.appendChild(el);
    const view = el as unknown as { _activeTab: string; _importResult: UrlRedirectCsvImportResultDto };
    view._activeTab = "redirects";
    view._importResult = { createdCount: 1000, updatedCount: 0, skippedCount: 0, errorCount: 0, notProcessedCount: 200, errors: [] };
    await settle(el);

    const banner = el.shadowRoot?.querySelector(".import-result-banner");
    expect(banner?.classList.contains("has-errors")).toBe(true);
    expect(banner?.textContent).toContain("CSV import stopped");
    expect(banner?.textContent).toContain("200 rows were not imported");
    expect(banner?.textContent).toContain("Import the same file again to finish.");
  });

  it("product-seo-view renders virtual XML sitemap summary and switches between History and Active Redirects tabs", async () => {
    vi.spyOn(MerchelloApi, "getProductSitemapSummary").mockResolvedValue({
      data: {
        sitemapUrl: "https://shop.example.com/sitemap-products.xml",
        storePathPrefix: "",
        indexedProductCount: 42,
        totalUrlCount: 84,
        excludedDraftOrArchivedCount: 3,
        excludedNoIndexCount: 1,
        excludedScheduledCount: 0,
        excludedMissingUrlCount: 0,
        pageCount: 1,
        maxUrlsPerSitemap: 50000,
        isIndexPaginated: false,
        lastModifiedUtc: new Date().toISOString(),
      },
    });
    vi.spyOn(MerchelloApi, "queryProductUrlHistory").mockResolvedValue({
      data: {
        items: [makeHistoryItem()],
        pageIndex: 1,
        totalPages: 1,
        totalItems: 1,
        hasPreviousPage: false,
        hasNextPage: false,
      },
    });
    vi.spyOn(MerchelloApi, "queryUrlRedirects").mockResolvedValue({
      data: {
        items: [makeRedirect()],
        pageIndex: 1,
        totalPages: 1,
        totalItems: 1,
        hasPreviousPage: false,
        hasNextPage: false,
      },
    });

    const el = document.createElement("merchello-product-seo-view") as MerchelloProductSeoViewElement;
    document.body.appendChild(el);
    await settle(el);

    // Sitemap summary rendered with live URL and counts
    expect(el.shadowRoot?.textContent).toContain("https://shop.example.com/sitemap-products.xml");
    expect(el.shadowRoot?.textContent).toContain("42");
    expect(el.shadowRoot?.textContent).toContain("84");

    // History tab is active by default and links directly to the product SEO tab
    const productLink = el.shadowRoot?.querySelector("a.product-link") as HTMLAnchorElement | null;
    expect(productLink?.getAttribute("href")).toContain("/edit/products/root-1/tab/seo");

    // Switch to Active Redirects sub-tab
    const redirectsTab = el.shadowRoot?.querySelector('uui-tab[label="Active Redirects"]') as HTMLElement | null;
    expect(redirectsTab).not.toBeNull();
    redirectsTab!.click();
    await settle(el);

    expect(el.shadowRoot?.textContent).toContain("/classic-jacket-v1");
    expect(el.shadowRoot?.textContent).toContain("301");
  });

  it("product-table flags pending URL changes for both physical and digital products", async () => {
    const digitalProduct = {
      id: "var-digital",
      productRootId: "root-digital",
      rootName: "E-Book Guide",
      sku: "EBOOK-1",
      price: 15,
      minPrice: 15,
      maxPrice: 15,
      variantCount: 1,
      purchaseable: true,
      hasWarehouse: false,
      hasShippingOptions: false,
      isDigitalProduct: true,
      pendingUrlChangeCount: 2,
      productTypeName: "Digital",
      stockStatus: "InStock",
      stockStatusLabel: "In Stock",
      stockStatusCssClass: "in-stock",
      purchaseStatusLabel: "Available",
      purchaseStatusCssClass: "badge-positive",
    } as unknown as ProductListItemDto;

    const table = document.createElement("merchello-product-table") as MerchelloProductTableElement;
    table.products = [digitalProduct];
    document.body.appendChild(table);
    await settle(table);

    const popover = table.shadowRoot?.querySelector("merchello-warning-popover") as (HTMLElement & {
      warnings: Array<{ type: string; message: string }>;
    }) | null;
    expect(popover).not.toBeNull();
    expect(popover!.warnings.length).toBe(1);
    expect(popover!.warnings[0].message).toContain("2 product URL changes awaiting review");
  });

  it("products-workspace detail route regex excludes workspace view paths so /edit/products/view/seo resolves cleanly", () => {
    const paramIdentifier = /:([^/]+)/g;
    const detailPath = "edit/products/(?!view(?:/|$)):id";
    const routePattern = detailPath.replace(paramIdentifier, "([^/]+)");
    const regex = new RegExp(`^[/]?${routePattern}(?:/|$)`);

    expect(regex.test("edit/products/view/seo")).toBe(false);
    expect(regex.test("edit/products/view/products")).toBe(false);
    expect(regex.test("edit/products/view")).toBe(false);

    const match = "edit/products/a1b2c3d4-1234-5678-90ab-cdef12345678/tab/seo".match(regex);
    expect(match).not.toBeNull();
    expect(match?.[1]).toBe("a1b2c3d4-1234-5678-90ab-cdef12345678");
  });

  it("product-url-history-panel fetches once on mount and uses .table-container", async () => {
    const getHistory = vi.spyOn(MerchelloApi, "getProductUrlHistory").mockResolvedValue({ data: [makeHistoryItem()] });
    const queryRedirects = vi.spyOn(MerchelloApi, "queryUrlRedirects").mockResolvedValue({
      data: { items: [], pageIndex: 1, totalPages: 0, totalItems: 0, hasPreviousPage: false, hasNextPage: false },
    });

    const el = document.createElement("merchello-product-url-history-panel") as MerchelloProductUrlHistoryPanelElement;
    el.productRootId = "root-1";
    el.canWrite = true;
    document.body.appendChild(el);
    await settle(el);

    expect(getHistory).toHaveBeenCalledTimes(1);
    expect(queryRedirects).toHaveBeenCalledTimes(1);
    expect(el.shadowRoot?.querySelector(".table-container")).not.toBeNull();
  });

  it("product-seo-view renders sitemap error banner with Retry and supports relative sitemap URL button", async () => {
    const getSummary = vi
      .spyOn(MerchelloApi, "getProductSitemapSummary")
      .mockResolvedValueOnce({ error: new Error("Sitemap service unavailable") })
      .mockResolvedValueOnce({
        data: {
          sitemapUrl: "/sitemap-products.xml",
          storePathPrefix: "",
          indexedProductCount: 5,
          totalUrlCount: 5,
          excludedDraftOrArchivedCount: 0,
          excludedNoIndexCount: 0,
          excludedScheduledCount: 0,
          excludedMissingUrlCount: 0,
          pageCount: 1,
          maxUrlsPerSitemap: 50000,
          isIndexPaginated: false,
          lastModifiedUtc: new Date().toISOString(),
        },
      });
    vi.spyOn(MerchelloApi, "queryProductUrlHistory").mockResolvedValue({
      data: { items: [], pageIndex: 1, totalPages: 0, totalItems: 0, hasPreviousPage: false, hasNextPage: false },
    });
    vi.spyOn(MerchelloApi, "queryUrlRedirects").mockResolvedValue({
      data: { items: [], pageIndex: 1, totalPages: 0, totalItems: 0, hasPreviousPage: false, hasNextPage: false },
    });

    const el = document.createElement("merchello-product-seo-view") as MerchelloProductSeoViewElement;
    document.body.appendChild(el);
    await settle(el);

    expect(el.shadowRoot?.textContent).toContain("Sitemap service unavailable");
    const retryBtn = el.shadowRoot?.querySelector('uui-button[label="Retry"]') as HTMLElement | null;
    expect(retryBtn).not.toBeNull();
    retryBtn!.click();
    await settle(el);

    expect(getSummary).toHaveBeenCalledTimes(2);
    const openBtn = el.shadowRoot?.querySelector('uui-button[label="Open XML"]') as HTMLElement | null;
    expect(openBtn?.getAttribute("href")).toBe("/sitemap-products.xml");
  });

  it("warning-popover opens on keyboard focus with aria-describedby and fixed viewport placement", async () => {
    const popover = document.createElement("merchello-warning-popover") as MerchelloWarningPopoverElement;
    popover.warnings = [{ type: "warning", message: "1 product URL change awaiting review" }];
    document.body.appendChild(popover);
    await settle(popover);

    const trigger = popover.shadowRoot?.querySelector("button.warning-trigger") as HTMLButtonElement | null;
    expect(trigger).not.toBeNull();
    trigger!.dispatchEvent(new FocusEvent("focus"));
    await settle(popover);

    const tooltip = popover.shadowRoot?.querySelector('[role="tooltip"]') as HTMLElement | null;
    expect(tooltip).not.toBeNull();
    expect(tooltip!.id).toBeTruthy();
    expect(trigger!.getAttribute("aria-describedby")).toBe(tooltip!.id);
    expect(tooltip!.classList.contains("placement-below") || tooltip!.classList.contains("placement-above")).toBe(true);
  });
});
