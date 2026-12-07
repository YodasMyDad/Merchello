import {
  DataSyncEntityType,
  type DataSyncColumnMappingDto,
  type DataSyncMigrationOverviewDto,
  type DataSyncTargetFieldDto,
} from "@product-import-export/types/data-sync.types.js";
import { formatNumber } from "@shared/utils/formatting.js";

export interface MigrationStepStatus {
  stepNumber: number;
  entityType: DataSyncEntityType;
  title: string;
  subtitle: string;
  icon: string;
  currentCount: number;
  countLabel: string;
  isComplete: boolean;
  isRecommendedNext: boolean;
}

export interface MappingStats {
  totalColumns: number;
  mappedColumns: number;
  exactMatches: number;
  suggestedMatches: number;
  requiredTotal: number;
  requiredMapped: number;
  missingRequiredLabels: string[];
}

export function getEntityLabel(entityType: DataSyncEntityType): string {
  switch (entityType) {
    case DataSyncEntityType.Products:
      return "Products";
    case DataSyncEntityType.Inventory:
      return "Inventory";
    case DataSyncEntityType.Customers:
      return "Customers";
    case DataSyncEntityType.Orders:
      return "Orders";
    default:
      return "Records";
  }
}

export function formatFileSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 B";
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${formatNumber(bytes / 1024, 1)} KB`;
  return `${formatNumber(bytes / (1024 * 1024), 2)} MB`;
}

export function triggerBlobDownload(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = fileName;
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  URL.revokeObjectURL(url);
}

export function getMigrationPipelineSteps(overview: DataSyncMigrationOverviewDto): MigrationStepStatus[] {
  const productsDone = overview.productRootCount > 0;
  const inventoryDone = overview.warehouseCount > 0 && overview.variantCount > 0;
  const customersDone = overview.customerCount > 0;
  const ordersDone = overview.totalInvoiceCount > 0;

  let nextEntity: DataSyncEntityType = DataSyncEntityType.Products;
  if (productsDone && !customersDone) {
    nextEntity = DataSyncEntityType.Customers;
  } else if (productsDone && customersDone && !ordersDone) {
    nextEntity = DataSyncEntityType.Orders;
  } else if (productsDone && !inventoryDone) {
    nextEntity = DataSyncEntityType.Inventory;
  }

  return [
    {
      stepNumber: 1,
      entityType: DataSyncEntityType.Products,
      title: "Products & Media",
      subtitle: "Import product catalog, options, variants, SEO, URLs, and re-host Shopify CDN images.",
      icon: "icon-box",
      currentCount: overview.productRootCount,
      countLabel: `${formatNumber(overview.productRootCount, 0)} ${overview.productRootCount === 1 ? "product" : "products"} · ${formatNumber(overview.variantCount, 0)} ${overview.variantCount === 1 ? "variant" : "variants"}`,
      isComplete: productsDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Products,
    },
    {
      stepNumber: 2,
      entityType: DataSyncEntityType.Inventory,
      title: "Warehouse Inventory",
      subtitle: "Sync per-location available or on-hand stock, HS codes, and packed dimensions.",
      icon: "icon-store",
      currentCount: overview.warehouseCount,
      countLabel: `${formatNumber(overview.warehouseCount, 0)} warehouse${overview.warehouseCount === 1 ? "" : "s"}`,
      isComplete: inventoryDone && overview.recentRuns.some((r) => r.entityType === DataSyncEntityType.Inventory),
      isRecommendedNext: nextEntity === DataSyncEntityType.Inventory,
    },
    {
      stepNumber: 3,
      entityType: DataSyncEntityType.Customers,
      title: "Customers & Addresses",
      subtitle: "Import customer profiles, phone, notes, tags, marketing consent, and saved addresses.",
      icon: "icon-users",
      currentCount: overview.customerCount,
      countLabel: `${formatNumber(overview.customerCount, 0)} ${overview.customerCount === 1 ? "customer" : "customers"} · ${formatNumber(overview.customerAddressCount, 0)} ${overview.customerAddressCount === 1 ? "address" : "addresses"}`,
      isComplete: customersDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Customers,
    },
    {
      stepNumber: 4,
      entityType: DataSyncEntityType.Orders,
      title: "Historical Orders",
      subtitle: "Import invoices, payments, refunds, and shipments linked to products & customers without triggering emails.",
      icon: "icon-receipt-dollar",
      currentCount: overview.totalInvoiceCount,
      countLabel: `${formatNumber(overview.totalInvoiceCount, 0)} ${overview.totalInvoiceCount === 1 ? "order" : "orders"} (${formatNumber(overview.importedInvoiceCount, 0)} imported)`,
      isComplete: ordersDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Orders,
    },
  ];
}

export function computeMappingStats(
  mappings: DataSyncColumnMappingDto[],
  targetFields: DataSyncTargetFieldDto[]
): MappingStats {
  const mappedTargets = new Set(
    mappings
      .map((m) => m.targetField)
      .filter((t): t is string => typeof t === "string" && t.length > 0)
  );

  const requiredFields = targetFields.filter((f) => f.required);
  const missingRequiredLabels = requiredFields
    .filter((f) => !mappedTargets.has(f.key))
    .map((f) => f.label);

  return {
    totalColumns: mappings.length,
    mappedColumns: mappedTargets.size,
    exactMatches: mappings.filter((m) => m.confidence === "exact" && m.targetField).length,
    suggestedMatches: mappings.filter((m) => m.confidence === "suggested" && m.targetField).length,
    requiredTotal: requiredFields.length,
    requiredMapped: requiredFields.length - missingRequiredLabels.length,
    missingRequiredLabels,
  };
}

export function getNextMigrationEntity(current: DataSyncEntityType): DataSyncEntityType | null {
  switch (current) {
    case DataSyncEntityType.Products:
      return DataSyncEntityType.Inventory;
    case DataSyncEntityType.Inventory:
      return DataSyncEntityType.Customers;
    case DataSyncEntityType.Customers:
      return DataSyncEntityType.Orders;
    default:
      return null;
  }
}
