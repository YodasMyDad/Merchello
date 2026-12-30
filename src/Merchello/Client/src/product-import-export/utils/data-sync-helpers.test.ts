import { describe, it, expect } from "vitest";
import {
  computeMappingStats,
  formatFileSize,
  getEntityLabel,
  getMigrationPipelineSteps,
  getNextMigrationEntity,
  hasChangesOfOthers,
} from "@product-import-export/utils/data-sync-helpers.js";
import {
  DataSyncDirection,
  DataSyncEntityType,
  DataSyncRunStatus,
  type DataSyncColumnMappingDto,
  type DataSyncMigrationOverviewDto,
  type DataSyncRunDto,
  type DataSyncSessionDto,
  type DataSyncTargetFieldDto,
} from "@product-import-export/types/data-sync.types.js";

describe("Changes of others in an import session", () => {
  const cell = (value: string | null, columnName = "Price") => ({ rowNumber: 2, columnName, value });
  const session = (cells: ReturnType<typeof cell>[], target: string | null = "Title"): DataSyncSessionDto =>
    ({ cellOverrides: cells, columnMappings: [{ sourceHeader: "Name", targetField: target }] }) as unknown as DataSyncSessionDto;

  const withOptions = (options: Partial<DataSyncSessionDto["options"]>): DataSyncSessionDto =>
    ({ ...session([]), options }) as DataSyncSessionDto;

  it.each([
    ["nothing changed", session([cell("5")]), session([cell("5")]), {}, false],
    ["a cell that was sent, with the name as the server writes it", session([]), session([cell("5")]), { cells: [cell("5", " price ")] }, false],
    ["another cell", session([]), session([cell("5"), cell("x", "Title")]), { cells: [cell("5")] }, true],
    ["another value in the same cell", session([cell("5")]), session([cell("1")]), {}, true],
    ["a cell that was sent and is different now", session([]), session([cell("1")]), { cells: [cell("5")] }, true],
    ["another mapping", session([]), session([], "Vendor"), {}, true],
    ["the mapping that was sent", session([]), session([], "Vendor"), { isMappingChanged: true }, false],
    ["another option", session([]), withOptions({ updateMode: 1 }), {}, true],
    ["another warehouse for a location", withOptions({ locationWarehouseMap: { a: "1" } }), withOptions({ locationWarehouseMap: { a: "2" } }), {}, true],
    ["the same options in another order", withOptions({ updateMode: 1, urlPrefix: "p" }), withOptions({ urlPrefix: "p", updateMode: 1 }), {}, false],
    ["the options that were sent", session([]), withOptions({ updateMode: 1 }), { isOptionsChanged: true }, false],
    ["another kind of data", session([]), { ...session([]), entityType: DataSyncEntityType.Orders }, {}, true],
    ["another source", session([]), { ...session([]), sourceAdapterAlias: "shopify" }, {}, true],
    ["the source that was sent", session([]), { ...session([]), sourceAdapterAlias: "shopify" }, { isSourceChanged: true }, false],
  ])("%s", (_name, before, after, sent, expected) => {
    expect(hasChangesOfOthers(before, after, sent)).toBe(expected);
  });
});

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

  it("computes migration pipeline recommendations strictly in Steps 1 to 6 order", () => {
    const baseOverview: DataSyncMigrationOverviewDto = {
      productRootCount: 7,
      variantCount: 60,
      warehouseCount: 1,
      shippingOptionCount: 0,
      reviewCount: 0,
      customerCount: 0,
      customerAddressCount: 0,
      pendingActivationCustomerCount: 0,
      totalInvoiceCount: 0,
      importedInvoiceCount: 0,
      storeCurrencyCode: "USD",
      invoiceNumberPrefix: "ORD-",
      isSimpleMode: true,
      defaultWarehouseId: null,
      activeRun: null,
      recentRuns: [],
      adapters: [],
    };

    // Products done, Inventory not yet imported -> Step 2 (Inventory) is Recommended Next
    const stepsAfterProducts = getMigrationPipelineSteps(baseOverview);
    expect(stepsAfterProducts).toHaveLength(6);
    expect(stepsAfterProducts[0].isComplete).toBe(true);
    expect(stepsAfterProducts[1].entityType).toBe(DataSyncEntityType.Inventory);
    expect(stepsAfterProducts[1].isComplete).toBe(false);
    expect(stepsAfterProducts[1].isRecommendedNext).toBe(true);
    expect(stepsAfterProducts[2].isRecommendedNext).toBe(false);
    expect(stepsAfterProducts[4].entityType).toBe(DataSyncEntityType.Shipping);
    expect(stepsAfterProducts[4].isComplete).toBe(false);
    expect(stepsAfterProducts[5].entityType).toBe(DataSyncEntityType.Reviews);
    expect(stepsAfterProducts[5].isComplete).toBe(false);

    // Once Inventory run exists -> Step 3 (Customers) becomes Recommended Next
    const inventoryRun = {
      id: "run-inv-1",
      sessionId: null,
      direction: DataSyncDirection.Import,
      directionLabel: "Import",
      entityType: DataSyncEntityType.Inventory,
      entityTypeLabel: "Inventory",
      sourceAdapterAlias: "shopify-csv",
      status: DataSyncRunStatus.Completed,
      statusLabel: "Completed",
      statusCssClass: "positive",
      currentStage: 5,
      stageMessage: null,
      totalItems: 60,
      itemsProcessed: 60,
      itemsCreated: 0,
      itemsUpdated: 60,
      itemsSkipped: 0,
      itemsFailed: 0,
      warningCount: 0,
      errorCount: 0,
      progressPercent: 100,
      requestedByUserName: null,
      inputFileName: null,
      outputFileName: null,
      canCancel: false,
      canRevert: false,
      hasExportArtifact: false,
      hasErrorReport: false,
      hasRedirectMap: false,
      startedAtUtc: null,
      completedAtUtc: null,
      revertedAtUtc: null,
      dateCreatedUtc: "2026-01-01T00:00:00Z",
      errorMessage: null,
      summary: null,
    } satisfies DataSyncRunDto;

    const stepsAfterInventory = getMigrationPipelineSteps({
      ...baseOverview,
      recentRuns: [inventoryRun],
    });
    expect(stepsAfterInventory[1].isComplete).toBe(true);
    expect(stepsAfterInventory[2].entityType).toBe(DataSyncEntityType.Customers);
    expect(stepsAfterInventory[2].isRecommendedNext).toBe(true);

    // When all 6 steps are complete -> no step is marked Recommended Next
    const allCompleteSteps = getMigrationPipelineSteps({
      ...baseOverview,
      recentRuns: [inventoryRun],
      customerCount: 10,
      totalInvoiceCount: 5,
      shippingOptionCount: 2,
      reviewCount: 4,
    });
    expect(allCompleteSteps.every((s) => s.isComplete)).toBe(true);
    expect(allCompleteSteps.some((s) => s.isRecommendedNext)).toBe(false);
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
