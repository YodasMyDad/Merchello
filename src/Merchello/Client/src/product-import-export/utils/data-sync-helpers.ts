import {
  DataSyncDirection,
  DataSyncEntityType,
  type DataSyncCellOverrideDto,
  type DataSyncColumnMappingDto,
  type DataSyncMigrationOverviewDto,
  type DataSyncSessionDto,
  type DataSyncTargetFieldDto,
} from "@product-import-export/types/data-sync.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import type { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";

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
      return lookupLocalizedTerm("merchello_products") ?? "Products";
    case DataSyncEntityType.Inventory:
      return lookupLocalizedTerm("merchelloImportExport_entityInventory") ?? "Inventory";
    case DataSyncEntityType.Customers:
      return lookupLocalizedTerm("merchello_customers") ?? "Customers";
    case DataSyncEntityType.Orders:
      return lookupLocalizedTerm("merchello_orders") ?? "Orders";
    case DataSyncEntityType.Shipping:
      return lookupLocalizedTerm("merchelloImportExport_entityShipping") ?? "Shipping";
    case DataSyncEntityType.Reviews:
      return lookupLocalizedTerm("merchello_reviews") ?? "Reviews";
    default:
      return lookupLocalizedTerm("merchelloImportExport_entityRecords") ?? "Records";
  }
}

export function formatFileSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 B";
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${formatNumber(bytes / 1024, 1)} KB`;
  return `${formatNumber(bytes / (1024 * 1024), 2)} MB`;
}

export { triggerBlobDownload } from "@shared/utils/file-download.js";

/**
 * True when the server returns a session with other cells, another mapping, other options or another kind of file than the
 * page had and sent: then someone else, such as an AI assistant, works on the same session.
 * @param sent - What the page itself changed. A new source or kind of data also gets a new mapping and options.
 */
export function hasChangesOfOthers(
  before: DataSyncSessionDto,
  after: DataSyncSessionDto,
  sent: { cells?: DataSyncCellOverrideDto[]; isMappingChanged?: boolean; isOptionsChanged?: boolean; isSourceChanged?: boolean } = {},
): boolean {
  const cellKey = (cell: DataSyncCellOverrideDto): string => `${cell.rowNumber}::${cell.columnName.trim().toLowerCase()}`;
  const known = new Map([...before.cellOverrides, ...(sent.cells ?? [])].map((cell) => [cellKey(cell), cell.value]));
  if (after.cellOverrides.some((cell) => !known.has(cellKey(cell)) || known.get(cellKey(cell)) !== cell.value)) return true;

  if (sent.isSourceChanged) return false;
  if (before.entityType !== after.entityType || before.sourceAdapterAlias !== after.sourceAdapterAlias) return true;

  const describeMapping = (session: DataSyncSessionDto): string =>
    JSON.stringify(session.columnMappings.map((mapping) => [mapping.sourceHeader, mapping.targetField ?? null]));
  if (!sent.isMappingChanged && describeMapping(before) !== describeMapping(after)) return true;
  return !sent.isOptionsChanged && describeOptions(before.options) !== describeOptions(after.options);
}

/** The options as a text that does not depend on the order of the keys. */
function describeOptions(options: unknown): string {
  return JSON.stringify(options, (_key, value: unknown) =>
    value && typeof value === "object" && !Array.isArray(value)
      ? Object.fromEntries(Object.entries(value).sort(([a], [b]) => (a < b ? -1 : 1)))
      : value,
  );
}

export const DATA_SYNC_ENTITY_ORDER: readonly DataSyncEntityType[] = [
  DataSyncEntityType.Products,
  DataSyncEntityType.Inventory,
  DataSyncEntityType.Customers,
  DataSyncEntityType.Orders,
  DataSyncEntityType.Shipping,
  DataSyncEntityType.Reviews,
];

export function getMigrationPipelineSteps(overview: DataSyncMigrationOverviewDto): MigrationStepStatus[] {
  const productsDone = overview.productRootCount > 0;
  const inventoryDone =
    overview.warehouseCount > 0 &&
    overview.variantCount > 0 &&
    overview.recentRuns.some((r) => r.entityType === DataSyncEntityType.Inventory);
  const customersDone = overview.customerCount > 0;
  const ordersDone = overview.totalInvoiceCount > 0;
  const shippingOptionCount = overview.shippingOptionCount ?? 0;
  const shippingDone = shippingOptionCount > 0;
  const reviewCount = overview.reviewCount ?? 0;
  const reviewsDone = reviewCount > 0;

  // Strictly follow Steps 1 -> 6 using each step's own completion state
  const stepCompletion: Array<{ entityType: DataSyncEntityType; isComplete: boolean }> = [
    { entityType: DataSyncEntityType.Products, isComplete: productsDone },
    { entityType: DataSyncEntityType.Inventory, isComplete: inventoryDone },
    { entityType: DataSyncEntityType.Customers, isComplete: customersDone },
    { entityType: DataSyncEntityType.Orders, isComplete: ordersDone },
    { entityType: DataSyncEntityType.Shipping, isComplete: shippingDone },
    { entityType: DataSyncEntityType.Reviews, isComplete: reviewsDone },
  ];
  const nextEntity = stepCompletion.find((step) => !step.isComplete)?.entityType ?? null;

  const productRootCountText = formatNumber(overview.productRootCount, 0);
  const variantCountText = formatNumber(overview.variantCount, 0);
  const warehouseCountText = formatNumber(overview.warehouseCount, 0);
  const shippingOptionCountText = formatNumber(shippingOptionCount, 0);
  const reviewCountText = formatNumber(reviewCount, 0);
  const customerCountText = formatNumber(overview.customerCount, 0);
  const addressCountText = formatNumber(overview.customerAddressCount, 0);
  const totalInvoiceCountText = formatNumber(overview.totalInvoiceCount, 0);
  const importedInvoiceCountText = formatNumber(overview.importedInvoiceCount, 0);

  const productPart = overview.productRootCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countProductSingular", productRootCountText) ?? `${productRootCountText} product`)
    : (lookupLocalizedTerm("merchelloImportExport_countProductPlural", productRootCountText) ?? `${productRootCountText} products`);
  const variantPart = overview.variantCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countVariantSingular", variantCountText) ?? `${variantCountText} variant`)
    : (lookupLocalizedTerm("merchelloImportExport_countVariantPlural", variantCountText) ?? `${variantCountText} variants`);
  const warehouseCountLabel = overview.warehouseCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countWarehouseSingular", warehouseCountText) ?? `${warehouseCountText} warehouse`)
    : (lookupLocalizedTerm("merchelloImportExport_countWarehousePlural", warehouseCountText) ?? `${warehouseCountText} warehouses`);
  const shippingCountLabel = shippingOptionCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countShippingOptionSingular", shippingOptionCountText) ?? `${shippingOptionCountText} shipping option`)
    : (lookupLocalizedTerm("merchelloImportExport_countShippingOptionPlural", shippingOptionCountText) ?? `${shippingOptionCountText} shipping options`);
  const reviewCountLabel = reviewCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countReviewSingular", reviewCountText) ?? `${reviewCountText} review`)
    : (lookupLocalizedTerm("merchelloImportExport_countReviewPlural", reviewCountText) ?? `${reviewCountText} reviews`);
  const customerPart = overview.customerCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countCustomerSingular", customerCountText) ?? `${customerCountText} customer`)
    : (lookupLocalizedTerm("merchelloImportExport_countCustomerPlural", customerCountText) ?? `${customerCountText} customers`);
  const addressPart = overview.customerAddressCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countAddressSingular", addressCountText) ?? `${addressCountText} address`)
    : (lookupLocalizedTerm("merchelloImportExport_countAddressPlural", addressCountText) ?? `${addressCountText} addresses`);
  const orderCountLabel = overview.totalInvoiceCount === 1
    ? (lookupLocalizedTerm("merchelloImportExport_countOrderImportedSingular", totalInvoiceCountText, importedInvoiceCountText) ?? `${totalInvoiceCountText} order (${importedInvoiceCountText} imported)`)
    : (lookupLocalizedTerm("merchelloImportExport_countOrderImportedPlural", totalInvoiceCountText, importedInvoiceCountText) ?? `${totalInvoiceCountText} orders (${importedInvoiceCountText} imported)`);

  return [
    {
      stepNumber: 1,
      entityType: DataSyncEntityType.Products,
      title: lookupLocalizedTerm("merchelloImportExport_stepProductsTitle") ?? "Products & Media",
      subtitle:
        lookupLocalizedTerm("merchelloImportExport_stepProductsSubtitle") ??
        "Import product catalogue, options, variants, SEO, URLs, and re-host Shopify CDN images.",
      icon: "icon-box",
      currentCount: overview.productRootCount,
      countLabel: `${productPart} · ${variantPart}`,
      isComplete: productsDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Products,
    },
    {
      stepNumber: 2,
      entityType: DataSyncEntityType.Inventory,
      title: lookupLocalizedTerm("merchelloImportExport_stepInventoryTitle") ?? "Warehouse Inventory",
      subtitle:
        lookupLocalizedTerm("merchelloImportExport_stepInventorySubtitle") ??
        "Sync per-location available or on-hand stock, HS codes, and packed dimensions.",
      icon: "icon-store",
      currentCount: overview.warehouseCount,
      countLabel: warehouseCountLabel,
      isComplete: inventoryDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Inventory,
    },
    {
      stepNumber: 3,
      entityType: DataSyncEntityType.Customers,
      title: lookupLocalizedTerm("merchelloImportExport_stepCustomersTitle") ?? "Customers & Addresses",
      subtitle:
        lookupLocalizedTerm("merchelloImportExport_stepCustomersSubtitle") ??
        "Import customer profiles, phone, notes, tags, marketing consent, and saved addresses.",
      icon: "icon-users",
      currentCount: overview.customerCount,
      countLabel: `${customerPart} · ${addressPart}`,
      isComplete: customersDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Customers,
    },
    {
      stepNumber: 4,
      entityType: DataSyncEntityType.Orders,
      title: lookupLocalizedTerm("merchelloImportExport_stepOrdersTitle") ?? "Historical Orders",
      subtitle:
        lookupLocalizedTerm("merchelloImportExport_stepOrdersSubtitle") ??
        "Import invoices, payments, refunds, and shipments linked to products & customers without triggering emails.",
      icon: "icon-receipt-dollar",
      currentCount: overview.totalInvoiceCount,
      countLabel: orderCountLabel,
      isComplete: ordersDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Orders,
    },
    {
      stepNumber: 5,
      entityType: DataSyncEntityType.Shipping,
      title: lookupLocalizedTerm("merchelloImportExport_stepShippingTitle") ?? "Shipping Profiles & Rates",
      subtitle:
        lookupLocalizedTerm("merchelloImportExport_stepShippingSubtitle") ??
        "Import shipping zones, country/state flat rates, price/weight/quantity tiers, and warehouse service regions.",
      icon: "icon-truck",
      currentCount: shippingOptionCount,
      countLabel: shippingCountLabel,
      isComplete: shippingDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Shipping,
    },
    {
      stepNumber: 6,
      entityType: DataSyncEntityType.Reviews,
      title: lookupLocalizedTerm("merchelloImportExport_stepReviewsTitle") ?? "Product Reviews",
      subtitle:
        lookupLocalizedTerm("merchelloImportExport_stepReviewsSubtitle") ??
        "Import reviews, ratings, replies, and customer photos from Judge.me, REVIEWS.io, Feefo, Trustpilot, or CSV.",
      icon: "icon-rate",
      currentCount: reviewCount,
      countLabel: reviewCountLabel,
      isComplete: reviewsDone,
      isRecommendedNext: nextEntity === DataSyncEntityType.Reviews,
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
    case DataSyncEntityType.Orders:
      return DataSyncEntityType.Shipping;
    case DataSyncEntityType.Shipping:
      return DataSyncEntityType.Reviews;
    default:
      return null;
  }
}

export function getFirstPermittedImportEntity(
  permissions: MerchelloPermissionsController,
  candidates: readonly DataSyncEntityType[] = DATA_SYNC_ENTITY_ORDER,
): DataSyncEntityType | null {
  return candidates.find((entity) => canImportDataSyncEntity(permissions, entity)) ?? null;
}

export function getFirstPermittedExportEntity(
  permissions: MerchelloPermissionsController,
  candidates: readonly DataSyncEntityType[] = DATA_SYNC_ENTITY_ORDER,
): DataSyncEntityType | null {
  return candidates.find((entity) => canExportDataSyncEntity(permissions, entity)) ?? null;
}

export function getNextPermittedMigrationEntity(
  current: DataSyncEntityType,
  permissions: MerchelloPermissionsController,
): DataSyncEntityType | null {
  let candidate = getNextMigrationEntity(current);
  while (candidate !== null) {
    if (canImportDataSyncEntity(permissions, candidate)) {
      return candidate;
    }
    candidate = getNextMigrationEntity(candidate);
  }
  return null;
}

export function canImportDataSyncEntity(
  permissions: MerchelloPermissionsController,
  entityType: DataSyncEntityType,
): boolean {
  switch (entityType) {
    case DataSyncEntityType.Products:
    case DataSyncEntityType.Inventory:
      return permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    case DataSyncEntityType.Customers:
      return permissions.has(MERCHELLO_PERMISSIONS.customersWrite);
    case DataSyncEntityType.Orders:
      return permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
    case DataSyncEntityType.Shipping:
      return permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    case DataSyncEntityType.Reviews:
      return permissions.has(MERCHELLO_PERMISSIONS.reviewsWrite);
    default:
      return false;
  }
}

export function canExportDataSyncEntity(
  permissions: MerchelloPermissionsController,
  entityType: DataSyncEntityType,
): boolean {
  switch (entityType) {
    case DataSyncEntityType.Products:
    case DataSyncEntityType.Inventory:
      return permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    case DataSyncEntityType.Customers:
      return permissions.has(MERCHELLO_PERMISSIONS.customersExport);
    case DataSyncEntityType.Orders:
      return permissions.hasAll([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersExport]);
    case DataSyncEntityType.Shipping:
      return permissions.has(MERCHELLO_PERMISSIONS.settingsRead);
    case DataSyncEntityType.Reviews:
      return permissions.has(MERCHELLO_PERMISSIONS.reviewsRead);
    default:
      return false;
  }
}

export function canRevertDataSyncEntity(
  permissions: MerchelloPermissionsController,
  entityType: DataSyncEntityType,
): boolean {
  switch (entityType) {
    case DataSyncEntityType.Products:
    case DataSyncEntityType.Inventory:
      return permissions.has(MERCHELLO_PERMISSIONS.catalogDelete);
    case DataSyncEntityType.Customers:
      return permissions.has(MERCHELLO_PERMISSIONS.customersErase);
    case DataSyncEntityType.Orders:
      return permissions.has(MERCHELLO_PERMISSIONS.ordersDelete);
    case DataSyncEntityType.Shipping:
      return permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    case DataSyncEntityType.Reviews:
      return permissions.has(MERCHELLO_PERMISSIONS.reviewsWrite);
    default:
      return false;
  }
}

export function canCancelDataSyncRun(
  permissions: MerchelloPermissionsController,
  entityType: DataSyncEntityType,
  direction: DataSyncDirection,
): boolean {
  return direction === DataSyncDirection.Export
    ? canExportDataSyncEntity(permissions, entityType)
    : canImportDataSyncEntity(permissions, entityType);
}
