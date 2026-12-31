import type {
  ProductOptionDto,
  ProductRootDetailDto,
  ProductVariantDto,
  SaveProductOptionDto,
  UpdateProductRootDto,
  UpdateVariantDto,
  UpdateWarehouseStockDto,
  VariantWarehouseStockDto,
} from "@products/types/product.types.js";
import { StockConflictError } from "@products/types/stock-conflict-error.js";

/**
 * Builds save requests that contain only what the user edited. A page can stay open while orders ship, a colleague
 * works on the same product or a schedule runs, so sending every loaded value back would undo those changes.
 */

function pickChanged<T extends object>(next: T, previous: T): Partial<T> {
  const changed = Object.entries(next).filter(
    ([key, value]) =>
      value !== undefined && JSON.stringify(value) !== JSON.stringify(previous[key as keyof T]),
  );
  return Object.fromEntries(changed) as Partial<T>;
}

/** The API ignores a null value, so clearing a field needs its explicit flag. */
function useClearFlag<T extends object>(changes: T, field: keyof T, clearFlag: keyof T): void {
  if (changes[field] === null) {
    delete changes[field];
    changes[clearFlag] = true as T[keyof T];
  }
}

function toProductRootValues(
  product: Partial<ProductRootDetailDto>,
  elementProperties: Record<string, unknown>,
): UpdateProductRootDto {
  const isSubscription = product.isSubscriptionProduct ?? false;
  return {
    rootName: product.rootName,
    rootImages: product.rootImages,
    rootUrl: product.rootUrl ?? "",
    googleShoppingFeedCategory: product.googleShoppingFeedCategory ?? "",
    vendor: product.vendor?.trim() || null,
    tags: product.tags ?? [],
    shoppingFeedBrand: product.shoppingFeedBrand ?? "",
    shoppingFeedCondition: product.shoppingFeedCondition ?? undefined,
    isDigitalProduct: product.isDigitalProduct,
    digitalDeliveryMethod: product.digitalDeliveryMethod ?? undefined,
    digitalFileIds: product.digitalFileIds ?? undefined,
    downloadLinkExpiryDays: product.downloadLinkExpiryDays ?? undefined,
    maxDownloadsPerLink: product.maxDownloadsPerLink ?? undefined,
    taxGroupId: product.taxGroupId,
    productTypeId: product.productTypeId,
    collectionIds: product.collectionIds,
    warehouseIds: product.warehouseIds,
    description: product.description ?? "",
    metaDescription: product.metaDescription ?? "",
    pageTitle: product.pageTitle ?? "",
    noIndex: product.noIndex,
    openGraphImage: product.openGraphImage ?? "",
    canonicalUrl: product.canonicalUrl ?? "",
    defaultPackageConfigurations: product.defaultPackageConfigurations,
    viewAlias: product.viewAlias ?? "",
    elementTypeAlias: product.elementTypeAlias ?? "",
    elementProperties: Object.keys(elementProperties).length > 0 ? elementProperties : undefined,
    status: product.status,
    publishAtUtc: product.publishAtUtc || null,
    unpublishAtUtc: product.unpublishAtUtc || null,
    isSubscriptionProduct: isSubscription,
    subscriptionBillingInterval: isSubscription ? (product.subscriptionBillingInterval ?? 30) : null,
    subscriptionBillingIntervalCount: isSubscription
      ? Math.max(1, product.subscriptionBillingIntervalCount ?? 1)
      : null,
    subscriptionTrialDays: isSubscription ? (product.subscriptionTrialDays ?? 0) : null,
    stripePriceId: isSubscription ? (product.stripePriceId?.trim() ?? "") : "",
    payPalPlanId: isSubscription ? (product.payPalPlanId?.trim() ?? "") : "",
    braintreePlanId: isSubscription ? (product.braintreePlanId?.trim() ?? "") : "",
  };
}

/** Product-level values that differ from the loaded product. */
export function buildProductRootChanges(
  original: ProductRootDetailDto,
  current: Partial<ProductRootDetailDto>,
  elementProperties: Record<string, unknown>,
  isSimpleMode: boolean,
): UpdateProductRootDto {
  const changes: UpdateProductRootDto = pickChanged(
    toProductRootValues(current, elementProperties),
    toProductRootValues(original, original.elementProperties ?? {}),
  );

  useClearFlag(changes, "vendor", "clearVendor");
  useClearFlag(changes, "publishAtUtc", "clearPublishAtUtc");
  useClearFlag(changes, "unpublishAtUtc", "clearUnpublishAtUtc");

  // Switching the element type resets its stored values, so the new type's values always go with it
  if (changes.elementTypeAlias !== undefined && Object.keys(elementProperties).length > 0) {
    changes.elementProperties = elementProperties;
  }

  if (isSimpleMode) {
    delete changes.warehouseIds;
    // Lets the server attach the default location to a physical product that has none
    if (!current.isDigitalProduct && !original.warehouseIds?.length) {
      changes.isDigitalProduct = false;
    }
  }

  return changes;
}

function toVariantValues(variant: Partial<ProductVariantDto>): Record<string, unknown> {
  return {
    name: variant.name ?? undefined,
    sku: variant.sku ?? "",
    gtin: variant.gtin ?? "",
    supplierSku: variant.supplierSku ?? "",
    price: variant.price,
    costOfGoods: variant.costOfGoods,
    onSale: variant.onSale,
    previousPrice: variant.previousPrice ?? null,
    saleStartUtc: variant.saleStartUtc || null,
    saleEndUtc: variant.saleEndUtc || null,
    availableForPurchase: variant.availableForPurchase,
    canPurchase: variant.canPurchase,
    images: variant.images,
    excludeRootProductImages: variant.excludeRootProductImages,
    url: variant.url ?? "",
    hsCode: variant.hsCode ?? "",
    packageConfigurations: variant.packageConfigurations,
    shoppingFeedTitle: variant.shoppingFeedTitle ?? "",
    shoppingFeedDescription: variant.shoppingFeedDescription ?? "",
    shoppingFeedColour: variant.shoppingFeedColour ?? "",
    shoppingFeedMaterial: variant.shoppingFeedMaterial ?? "",
    shoppingFeedSize: variant.shoppingFeedSize ?? "",
    shoppingFeedBrand: variant.shoppingFeedBrand ?? "",
    shoppingFeedCondition: variant.shoppingFeedCondition ?? "",
    shoppingFeedWidth: variant.shoppingFeedWidth ?? "",
    shoppingFeedHeight: variant.shoppingFeedHeight ?? "",
    removeFromFeed: variant.removeFromFeed,
    isPreOrder: variant.isPreOrder ?? false,
    expectedReleaseDateUtc: variant.expectedReleaseDateUtc || null,
  };
}

/** Variant values that differ from the loaded variant, or undefined when nothing was edited. */
export function buildVariantChanges(
  original: ProductVariantDto,
  current: Partial<ProductVariantDto>,
): UpdateVariantDto | undefined {
  const changes = pickChanged(toVariantValues(current), toVariantValues(original)) as UpdateVariantDto;

  useClearFlag(changes, "previousPrice", "clearPreviousPrice");
  useClearFlag(changes, "saleStartUtc", "clearSaleStartUtc");
  useClearFlag(changes, "saleEndUtc", "clearSaleEndUtc");
  useClearFlag(changes, "expectedReleaseDateUtc", "clearExpectedReleaseDateUtc");

  const warehouseStock = buildWarehouseStockChanges(original.warehouseStock, current.warehouseStock);
  if (warehouseStock) changes.warehouseStock = warehouseStock;

  return Object.keys(changes).length > 0 ? changes : undefined;
}

/**
 * Stock settings that differ from the loaded rows. An edited stock figure carries the figure it replaced, so the
 * server can refuse it when stock has moved in the meantime.
 */
export function buildWarehouseStockChanges(
  original: VariantWarehouseStockDto[] | undefined,
  current: VariantWarehouseStockDto[] | undefined,
): UpdateWarehouseStockDto[] | undefined {
  const rows = (current ?? []).flatMap((row): UpdateWarehouseStockDto[] => {
    const before = original?.find((ws) => ws.warehouseId === row.warehouseId);
    const change: UpdateWarehouseStockDto = { warehouseId: row.warehouseId };

    if (row.stock !== before?.stock) {
      change.stock = row.stock;
      change.expectedStock = before?.stock ?? 0;
    }
    if ((row.reorderPoint ?? null) !== (before?.reorderPoint ?? null)) change.reorderPoint = row.reorderPoint ?? null;
    if (row.trackStock !== before?.trackStock) change.trackStock = row.trackStock;
    if ((row.allowBackorder ?? false) !== (before?.allowBackorder ?? false)) {
      change.allowBackorder = row.allowBackorder ?? false;
    }
    if ((row.backorderLimit ?? null) !== (before?.backorderLimit ?? null)) {
      if (row.backorderLimit == null) change.clearBackorderLimit = true;
      else change.backorderLimit = row.backorderLimit;
    }

    return Object.keys(change).length > 1 ? [change] : [];
  });

  return rows.length > 0 ? rows : undefined;
}

/**
 * After a refused save, takes over the live stock figures that the error showed to the user, so that saving again
 * confirms them. All other figures stay as loaded, so the server still refuses them when they are out of date.
 */
export function acceptLiveStock(loaded: ProductVariantDto, error: Error): ProductVariantDto {
  if (!(error instanceof StockConflictError)) return loaded;

  const conflicts = error.stockConflicts.filter((conflict) => conflict.variantId === loaded.id);
  if (conflicts.length === 0) return loaded;

  return {
    ...loaded,
    warehouseStock: loaded.warehouseStock.map((ws) => {
      const conflict = conflicts.find((c) => c.warehouseId === ws.warehouseId);
      return conflict ? { ...ws, stock: conflict.liveStock } : ws;
    }),
  };
}

/** True when the server did not keep a schedule date, because it had passed, and the user did not clear it. */
export function isScheduleDateRemoved(
  original: ProductRootDetailDto,
  request: UpdateProductRootDto,
  saved: ProductRootDetailDto,
): boolean {
  return (
    (Boolean(request.publishAtUtc || original.publishAtUtc) && !saved.publishAtUtc && !request.clearPublishAtUtc) ||
    (Boolean(request.unpublishAtUtc || original.unpublishAtUtc) &&
      !saved.unpublishAtUtc &&
      !request.clearUnpublishAtUtc)
  );
}

/**
 * Applies the user's option edits to the latest saved options, so options and values that someone else added since
 * the page opened (and their variants) are kept.
 */
export function mergeOptionEdits(
  latest: ProductOptionDto[],
  original: ProductOptionDto[],
  current: ProductOptionDto[],
): ProductOptionDto[] {
  const hasId = (items: Array<{ id: string }>, id: string): boolean => items.some((item) => item.id === id);
  const content = (option: ProductOptionDto): string => JSON.stringify({ ...option, sortOrder: 0 });

  const merged = current.flatMap((option): ProductOptionDto[] => {
    const before = original.find((o) => o.id === option.id);
    if (!before) return [option];
    const live = latest.find((o) => o.id === option.id);
    if (!live) return [];
    if (content(option) === content(before)) return [live];

    const kept = option.values.filter((v) => !hasId(before.values, v.id) || hasId(live.values, v.id));
    const addedElsewhere = live.values.filter((v) => !hasId(before.values, v.id) && !hasId(option.values, v.id));
    return [{ ...option, values: [...kept, ...addedElsewhere] }];
  });

  return [...merged, ...latest.filter((o) => !hasId(original, o.id) && !hasId(current, o.id))];
}

export function toSaveOptionRequests(options: ProductOptionDto[]): SaveProductOptionDto[] {
  return options.map((opt, index) => ({
    id: opt.id,
    name: opt.name,
    alias: opt.alias ?? undefined,
    sortOrder: index,
    optionTypeAlias: opt.optionTypeAlias ?? undefined,
    optionUiAlias: opt.optionUiAlias ?? undefined,
    isVariant: opt.isVariant,
    isMultiSelect: opt.isVariant ? false : (opt.isMultiSelect ?? true),
    isRequired: opt.isVariant ? false : (opt.isRequired ?? false),
    inputType: opt.isVariant ? 0 : (opt.inputType ?? 0),
    maxLength: opt.isVariant ? null : (opt.maxLength ?? null),
    validationRegex: opt.isVariant ? null : (opt.validationRegex ?? null),
    allowedFileExtensions: opt.isVariant ? null : (opt.allowedFileExtensions ?? null),
    maxFileSizeBytes: opt.isVariant ? null : (opt.maxFileSizeBytes ?? null),
    values: opt.values.map((val, valIndex) => ({
      id: val.id,
      name: val.name,
      sortOrder: valIndex,
      hexValue: val.hexValue ?? undefined,
      mediaKey: val.mediaKey ?? undefined,
      priceAdjustment: val.priceAdjustment,
      costAdjustment: val.costAdjustment,
      skuSuffix: val.skuSuffix ?? undefined,
      weightKg: val.weightKg ?? undefined,
    })),
  }));
}
