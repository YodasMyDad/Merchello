import { describe, it, expect } from "vitest";
import {
  computeMappingStats,
  formatFileSize,
  getEntityLabel,
  getMigrationPipelineSteps,
  getNextMigrationEntity,
} from "@product-import-export/utils/data-sync-helpers.js";
import {
  DataSyncEntityType,
  type DataSyncColumnMappingDto,
  type DataSyncMigrationOverviewDto,
  type DataSyncTargetFieldDto,
} from "@product-import-export/types/data-sync.types.js";

describe("data-sync-helpers", () => {
  it("formats file sizes consistently without .toFixed", () => {
    expect(formatFileSize(0)).toBe("0 B");
    expect(formatFileSize(512)).toBe("512 B");
    expect(formatFileSize(2048)).toContain("KB");
    expect(formatFileSize(2 * 1024 * 1024)).toContain("MB");
  });

  it("returns entity labels and next migration step in canonical order", () => {
    expect(getEntityLabel(DataSyncEntityType.Products)).toBe("Products");
    expect(getEntityLabel(DataSyncEntityType.Shipping)).toBe("Shipping");
    expect(getEntityLabel(DataSyncEntityType.Reviews)).toBe("Reviews");
    expect(getNextMigrationEntity(DataSyncEntityType.Products)).toBe(DataSyncEntityType.Inventory);
    expect(getNextMigrationEntity(DataSyncEntityType.Inventory)).toBe(DataSyncEntityType.Customers);
    expect(getNextMigrationEntity(DataSyncEntityType.Customers)).toBe(DataSyncEntityType.Orders);
    expect(getNextMigrationEntity(DataSyncEntityType.Orders)).toBe(DataSyncEntityType.Shipping);
    expect(getNextMigrationEntity(DataSyncEntityType.Shipping)).toBe(DataSyncEntityType.Reviews);
    expect(getNextMigrationEntity(DataSyncEntityType.Reviews)).toBeNull();
  });

  it("computes migration pipeline recommendations based on current store state", () => {
    const overview: DataSyncMigrationOverviewDto = {
      productRootCount: 7,
      variantCount: 60,
      warehouseCount: 1,
      shippingOptionCount: 0,
      reviewCount: 0,
      customerCount: 0,
      customerAddressCount: 0,
      totalInvoiceCount: 0,
      importedInvoiceCount: 0,
      storeCurrencyCode: "USD",
      invoiceNumberPrefix: "JITS-",
      isSimpleMode: true,
      defaultWarehouseId: null,
      activeRun: null,
      recentRuns: [],
      adapters: [],
    };

    const steps = getMigrationPipelineSteps(overview);
    expect(steps).toHaveLength(6);
    expect(steps[0].isComplete).toBe(true);
    expect(steps[2].entityType).toBe(DataSyncEntityType.Customers);
    expect(steps[2].isRecommendedNext).toBe(true);
    expect(steps[4].entityType).toBe(DataSyncEntityType.Shipping);
    expect(steps[4].isComplete).toBe(false);
    expect(steps[5].entityType).toBe(DataSyncEntityType.Reviews);
    expect(steps[5].isComplete).toBe(false);
  });

  it("computes column mapping stats including missing required fields", () => {
    const targetFields: DataSyncTargetFieldDto[] = [
      { key: "Handle", label: "Handle", group: "Core", required: true, dataType: "string", maxLength: 1000, description: null },
      { key: "Title", label: "Title", group: "Core", required: false, dataType: "string", maxLength: 500, description: null },
    ];
    const mappings: DataSyncColumnMappingDto[] = [
      { sourceHeader: "Title", targetField: "Title", confidence: "exact", sampleValues: ["Belt"] },
      { sourceHeader: "Extra", targetField: null, confidence: "unmapped", sampleValues: [] },
    ];

    const stats = computeMappingStats(mappings, targetFields);
    expect(stats.totalColumns).toBe(2);
    expect(stats.mappedColumns).toBe(1);
    expect(stats.requiredMapped).toBe(0);
    expect(stats.missingRequiredLabels).toEqual(["Handle"]);
  });
});
