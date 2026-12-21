import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
// @ts-expect-error Pure JS ES module from Merchello.Site starter scripts
import { registerProductPage } from "../../../../Merchello.Site/wwwroot/scripts/storefront/product-page.js";
// @ts-expect-error Pure JS ES module from Merchello.Site starter scripts
import { registerBasketPage } from "../../../../Merchello.Site/wwwroot/scripts/storefront/basket-page.js";

function createMockAlpine() {
  const factories: Record<string, (...args: unknown[]) => Record<string, unknown>> = {};
  const toasts: Array<{ message: string; type: string }> = [];
  const stores: Record<string, Record<string, unknown>> = {
    currency: {
      code: "GBP",
      formatDisplayPrice: (val: number) => `£${Number(val).toFixed(2)}`,
    },
    toast: {
      show: (message: string, type: string) => toasts.push({ message, type }),
    },
    basket: {
      originId: "alpine-1",
      update: vi.fn(),
    },
    country: {
      code: "GB",
      name: "United Kingdom",
    },
  };

  return {
    toasts,
    stores,
    Alpine: {
      data: (name: string, fn: (...args: unknown[]) => Record<string, unknown>) => {
        factories[name] = fn;
      },
      store: (name: string) => stores[name],
    },
    create: (name: string, ...args: unknown[]) => {
      const instance = factories[name](...args);
      instance.$nextTick = (cb: () => void) => cb();
      return instance;
    },
  };
}

interface ProductPageInstance {
  quantity: number;
  maxQuantity: number;
  formattedTaxNote: string;
  priceTiers: Array<{ minQuantity: number; maxQuantity: number | null; unitPrice: number; formattedUnitPrice: string; savingsPercentage: number | null }>;
  activePriceTier: { minQuantity: number };
  displayTotalPrice: number;
  formattedLineTotal: string;
  statusAnnouncement: string;
  customProperties: Record<string, string | undefined>;
  isTierAvailable(tier: unknown): boolean;
  selectPriceTier(minQuantity: number): void;
  uploadCustomFile(optionId: string, key: string, event: { target: { files: File[]; value: string } }): Promise<void>;
  getUploadedFileName(optionId: string): string;
  getUploadedFilePreviewUrl(optionId: string): string;
  getAddonValidationError(optionId: string): string;
  setCustomProperty(optionId: string, key: string, value: string): void;
  validateRequiredAddons(): boolean;
}

interface BasketPageInstance {
  getCustomPropertyEntries(item: { customProperties?: Record<string, string> }): Array<{
    key: string;
    label: string;
    value: string;
    fullValue: string;
    isTruncated: boolean;
  }>;
}

describe("Starter Site storefront scripts (product-page.js & basket-page.js)", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  afterEach(() => {
    delete (window as { MerchelloApi?: unknown }).MerchelloApi;
  });

  it("productPage supports wholesale volume tiers >= 100, disables tiers exceeding stock, announces selection, and aligns GAD with bulk tiers", () => {
    const mock = createMockAlpine();
    registerProductPage(mock.Alpine);

    const page = mock.create("productPage", {
      productId: "root-1",
      selectedVariantId: "var-1",
      currencyCode: "GBP",
      currencySymbol: "£",
      decimalPlaces: 2,
      maxLineItemQuantity: 10000,
      includesTax: true,
      taxRate: 20,
      incTaxRateTemplate: "inc. {0}% tax",
      googleAutoDiscount: {
        offerId: "var-1",
        discountedPrice: 45,
        discountPercentage: 10,
        currencyCode: "GBP",
        pageExpiryUtc: new Date(Date.now() + 3600_000).toISOString(),
      },
      variants: [
        {
          id: "var-1",
          name: "Wholesale Tee",
          price: 50,
          displayPrice: 50,
          formattedDisplayPrice: "£50.00",
          includesTax: true,
          taxRate: 20,
          availableForPurchase: true,
          canShipToLocation: true,
          trackStock: true,
          totalStock: 250,
          isBackorder: false,
          priceTiers: [
            { minQuantity: 1, maxQuantity: 99, unitPrice: 50, formattedUnitPrice: "£50.00", savingsPercentage: null },
            { minQuantity: 100, maxQuantity: 249, unitPrice: 40, formattedUnitPrice: "£40.00", savingsPercentage: 20 },
            { minQuantity: 500, maxQuantity: null, unitPrice: 30, formattedUnitPrice: "£30.00", savingsPercentage: 40 },
          ],
        },
      ],
    }) as unknown as ProductPageInstance;

    // Max quantity derives from stock (250), not hardcoded 99
    expect(page.maxQuantity).toBe(250);
    expect(page.formattedTaxNote).toBe("inc. 20% tax");
    expect(page.isTierAvailable(page.priceTiers[1])).toBe(true);
    // 500+ tier exceeds available stock (250) and is unavailable
    expect(page.isTierAvailable(page.priceTiers[2])).toBe(false);

    // Qty=1 with GAD £45 (10% off £50) uses £45
    expect(page.displayTotalPrice).toBe(45);

    // Selecting 100+ tier sets quantity=100, updates activePriceTier, announces selection,
    // and never inflates price back up to GAD's £45 (applies GAD 10% to bulk tier £40 -> £36)
    page.selectPriceTier(100);
    expect(page.quantity).toBe(100);
    expect(page.activePriceTier.minQuantity).toBe(100);
    expect(page.displayTotalPrice).toBe(36);
    expect(page.formattedLineTotal).toBe("£3,600.00");
    expect(page.statusAnnouncement).toContain("Quantity set to 100");

    // Trying to select unavailable 500+ tier does not silently clamp quantity
    page.selectPriceTier(500);
    expect(page.quantity).toBe(100);
    expect(page.statusAnnouncement).toContain("exceeds available stock");
  });

  it("productPage clears stale uploaded file on failed replacement, clears optional field errors, and enforces decimal/date validation", async () => {
    const mock = createMockAlpine();
    registerProductPage(mock.Alpine);

    const origCreateObjectUrl = URL.createObjectURL;
    const origRevokeObjectUrl = URL.revokeObjectURL;
    const createObjectUrlSpy = vi.fn().mockReturnValue("blob:preview-1");
    const revokeObjectUrlSpy = vi.fn();
    URL.createObjectURL = createObjectUrlSpy;
    URL.revokeObjectURL = revokeObjectUrlSpy;

    try {
      const uploadMock = vi
        .fn()
        .mockResolvedValueOnce({
          success: true,
          data: { opaqueToken: "4f9c2a8b1d0e4f6a9c3b2a1e0d8c7b6a.png", originalFileName: "logo.png", sizeBytes: 1024 },
        })
        .mockResolvedValueOnce({
          success: false,
          error: "File contents do not match declared format.",
        });
      (window as { MerchelloApi?: unknown }).MerchelloApi = {
        basket: { uploadCustomFile: uploadMock },
      };

      const page = mock.create("productPage", {
        selectedVariantId: "var-1",
        variants: [{ id: "var-1", displayPrice: 20, availableForPurchase: true, canShipToLocation: true }],
        addonOptions: [
          { id: "opt-file", name: "Artwork", propertyKey: "artwork_file", inputType: "FileUpload", isRequired: true },
          { id: "opt-num", name: "Width (cm)", propertyKey: "width_cm", inputType: "Number", isRequired: false },
          { id: "opt-date", name: "Delivery Date", propertyKey: "delivery_date", inputType: "Date", isRequired: false },
        ],
      }) as unknown as ProductPageInstance;

      // 1. Valid initial upload stores token, preview URL, and size
      const goodFile = new File([new Uint8Array([1, 2, 3])], "logo.png", { type: "image/png" });
      await page.uploadCustomFile("opt-file", "artwork_file", { target: { files: [goodFile], value: "logo.png" } });
      expect(page.getUploadedFileName("opt-file")).toBe("logo.png");
      expect(page.getUploadedFilePreviewUrl("opt-file")).toBe("blob:preview-1");
      expect(page.customProperties.artwork_file).toBe("4f9c2a8b1d0e4f6a9c3b2a1e0d8c7b6a.png");
      expect(createObjectUrlSpy).toHaveBeenCalledTimes(1);

      // 2. Failed replacement upload clears previous uploaded file & custom property so stale file cannot be submitted
      const badExtFile = new File(["evil"], "bad.exe", { type: "application/octet-stream" });
      const fakeInput = { files: [badExtFile], value: "bad.exe" };
      await page.uploadCustomFile("opt-file", "artwork_file", { target: fakeInput });
      expect(page.getUploadedFileName("opt-file")).toBe("");
      expect(page.customProperties.artwork_file).toBeUndefined();
      expect(page.getAddonValidationError("opt-file")).toContain("File type is not allowed");
      expect(revokeObjectUrlSpy).toHaveBeenCalledWith("blob:preview-1");
      expect(fakeInput.value).toBe("");

      // 3. Number validation rejects Infinity / 1e5 and clearing optional field clears the validation error
      page.setCustomProperty("opt-num", "width_cm", "Infinity");
      page.validateRequiredAddons();
      expect(page.getAddonValidationError("opt-num")).toContain("valid number");

      page.setCustomProperty("opt-num", "width_cm", "1e5");
      page.validateRequiredAddons();
      expect(page.getAddonValidationError("opt-num")).toContain("valid number");

      page.setCustomProperty("opt-num", "width_cm", "");
      expect(page.getAddonValidationError("opt-num")).toBe("");

      // 4. Date validation rejects invalid calendar dates like 2026-02-31 and accepts 2026-06-15
      page.setCustomProperty("opt-date", "delivery_date", "2026-02-31");
      page.validateRequiredAddons();
      expect(page.getAddonValidationError("opt-date")).toContain("valid date");

      page.setCustomProperty("opt-date", "delivery_date", "2026-06-15");
      page.validateRequiredAddons();
      expect(page.getAddonValidationError("opt-date")).toBe("");
    } finally {
      URL.createObjectURL = origCreateObjectUrl;
      URL.revokeObjectURL = origRevokeObjectUrl;
    }
  });

  it("basketPage formats alias keys, masks opaque upload tokens with extension, and truncates long values cleanly", () => {
    const mock = createMockAlpine();
    registerBasketPage(mock.Alpine);

    const basket = mock.create("basketPage", { items: [], isEmpty: true }, {}) as unknown as BasketPageInstance;
    const longNote = "A".repeat(180);
    const entries = basket.getCustomPropertyEntries({
      customProperties: {
        gift_note: longNote,
        engravingLine1: "Best Wishes",
        artwork_file: "4f9c2a8b1d0e4f6a9c3b2a1e0d8c7b6a.pdf",
      },
    });

    expect(entries).toHaveLength(3);
    expect(entries[0].label).toBe("Gift Note");
    expect(entries[0].isTruncated).toBe(true);
    expect(entries[0].value.length).toBeLessThan(150);
    expect(entries[0].fullValue).toBe(longNote);

    expect(entries[1].label).toBe("Engraving Line 1");
    expect(entries[1].value).toBe("Best Wishes");
    expect(entries[1].isTruncated).toBe(false);

    expect(entries[2].label).toBe("Artwork File");
    expect(entries[2].value).toBe("Uploaded file (PDF)");
  });
});
