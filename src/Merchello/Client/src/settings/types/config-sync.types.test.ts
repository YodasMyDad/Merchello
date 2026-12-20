import { describe, expect, it } from "vitest";
import type {
  ConfigSyncImportRequestDto,
  StoreConfigSnapshotDto,
} from "@settings/types/config-sync.types.js";
import enSettings from "@localization/dictionaries/en/settings.json";

describe("ConfigSync DTO & localization parity (S13-09)", () => {
  it("supports returnReasons on StoreConfigSnapshotDto and includeReturnReasons on ConfigSyncImportRequestDto", () => {
    const snapshot: StoreConfigSnapshotDto = {
      schemaVersion: "1.0",
      exportedAtUtc: "2026-01-01T00:00:00Z",
      storeKey: "default",
      storeSettings: {
        storeKey: "default",
        storeCurrencyCode: "USD",
        defaultShippingCountry: "US",
        displayPricesIncTax: false,
        pricesIncludeTax: false,
        shippingPricesIncludeTax: false,
        freezeBasketPrices: true,
        priceFreezeDurationMinutes: 1440,
        enableCrossBorderDynamicVat: false,
        homeTaxCountryCode: "US",
        showStockLevels: false,
        lowStockThreshold: 5,
        invoiceNumberPrefix: "INV-",
        orderRoundingMode: "Default",
        taxCalculationSource: "Destination",
        measurementSystem: "Metric",
        storeMode: "Simple",
        headlessCatalogRequireApiKey: false,
        returns: { returnWindowDays: 30 },
        reviews: { enabled: true },
      },
      taxGroups: [],
      markets: [],
      customOrderStatuses: [],
      returnReasons: [{ name: "Damaged item", isActive: true }],
      documentTemplates: [],
      emailTemplates: [],
      providerMetadata: [],
    };

    const request: ConfigSyncImportRequestDto = {
      snapshot,
      dryRun: true,
      includeReturnReasons: false,
    };

    expect(request.snapshot.returnReasons).toHaveLength(1);
    expect(request.includeReturnReasons).toBe(false);
  });

  it("mentions Return Reasons in English Config Sync intro and apply-confirm copy", () => {
    expect(enSettings.merchelloSettings.configSyncIntroBody).toContain("Return Reasons");
    expect(enSettings.merchelloSettings.configSyncApplyConfirmContent.toLowerCase()).toContain("return reasons");
  });
});
