// Product types matching the API DTOs

// ============================================
// Stock Status Types
// ============================================

/**
 * Stock status classification for products and variants.
 * Calculated by the backend to ensure consistency - frontend should use this
 * instead of comparing stock against threshold locally.
 */
export type StockStatus = "InStock" | "LowStock" | "OutOfStock" | "Untracked";

// ============================================
// Rich Text Editor Value Types
// ============================================

/** Block layout item for RTE blocks */
export interface RteBlockLayoutItem {
  contentKey: string;
  settingsKey?: string;
}

/** Block data model */
export interface BlockDataModel {
  key: string;
  contentTypeKey: string;
  values: Array<{ alias: string; value: unknown }>;
}

/** Block expose model */
export interface BlockExposeModel {
  contentKey: string;
  culture: string | null;
  segment: string | null;
}

/** Rich text block value structure */
export interface RichTextBlockValue {
  layout: Record<string, RteBlockLayoutItem[]>;
  contentData: BlockDataModel[];
  settingsData: BlockDataModel[];
  expose: BlockExposeModel[];
}

/** Full rich text editor value as stored/sent to API */
export interface RichTextEditorValue {
  markup: string;
  blocks: RichTextBlockValue | null;
}

// ============================================
// Product DTOs
// ============================================

/** Product view information returned by the views endpoint */
export interface ProductViewDto {
  alias: string;
  virtualPath: string;
}

/** Autocomplete result for Google Shopping categories */
export interface GoogleShoppingCategoryResultDto {
  countryCode: string;
  sourceUrl: string;
  categories: string[];
}

/** Element type list item for pickers */
export interface ElementTypeListItemDto {
  key: string;
  alias: string;
  name: string;
}

export interface ProductDetailDto {
  id: string;
  productRootId: string;
  name: string;
  sku: string | null;
  price: number;
}

/**
 * Result of looking up a product variant by ID.
 * Used by property editors to detect deleted products.
 */
export interface VariantLookupDto {
  /** The requested variant ID */
  id: string;
  /** Whether the variant was found in the database */
  found: boolean;
  /** The product root ID (if found) */
  productRootId?: string;
  /** The product root name (if found) */
  rootName?: string;
  /** The variant name (if found). May contain option values like "Red / Large" */
  name?: string;
  /** The variant SKU (if found) */
  sku?: string;
  /** The variant price (if found) */
  price?: number;
  /** The first image URL for the variant (if found). Falls back to root images */
  imageUrl?: string;
}

export interface ProductListItemDto {
  id: string;
  productRootId: string;
  rootName: string;
  sku: string | null;
  price: number;
  minPrice: number | null;
  maxPrice: number | null;
  purchaseable: boolean;
  /** Display label for purchase status (backend source of truth) */
  purchaseStatusLabel: string;
  /** CSS class for purchase status badge (backend source of truth) */
  purchaseStatusCssClass: string;
  variantCount: number;
  productTypeName: string;
  vendor?: string | null;
  tags?: string[];
  collectionNames: string[];
  imageUrl: string | null;
  hasWarehouse: boolean;
  hasShippingOptions: boolean;
  isDigitalProduct: boolean;
  /** Priority order for warehouse-specific product lists. Only populated when querying by WarehouseId. */
  priorityOrder: number | null;
  /** Publishing lifecycle status (Draft=0, Active=10, Archived=20) */
  status?: ProductStatus | string;
  /** Display label for publishing lifecycle status (backend source of truth) */
  statusLabel?: string;
  /** CSS class for publishing lifecycle status badge (backend source of truth) */
  statusCssClass?: string;
  /** Whether this product is a recurring subscription product */
  isSubscriptionProduct?: boolean;
  /** Whether this variant is configured as a product bundle */
  isBundle?: boolean;
  /** Number of unreviewed product URL/slug changes awaiting redirect activation or dismissal */
  pendingUrlChangeCount?: number;
}

// Full product root for editing
export interface ProductPackageDto {
  weight: number;
  lengthCm: number | null;
  widthCm: number | null;
  heightCm: number | null;
}

/** Publishing lifecycle status (matches C# ProductStatus: Draft=0, Active=10, Archived=20) */
export type ProductStatus = 0 | 10 | 20;

/** Custom option input type (matches C# OptionInputType: Select=0, Text=10, TextArea=20, Date=30, Number=40, FileUpload=50) */
export type OptionInputType = 0 | 10 | 20 | 30 | 40 | 50;

export interface ProductRootDetailDto {
  id: string;
  rootName: string;
  rootImages: string[];
  rootUrl: string | null;
  googleShoppingFeedCategory: string | null;
  vendor?: string | null;
  tags?: string[];
  shoppingFeedBrand: string | null;
  shoppingFeedCondition: string | null;
  isDigitalProduct: boolean;
  digitalDeliveryMethod: string | null;
  digitalFileIds: string[] | null;
  downloadLinkExpiryDays: number | null;
  maxDownloadsPerLink: number | null;
  /** Aggregate stock status across all variants - calculated by backend (single source of truth) */
  aggregateStockStatus: StockStatus;
  /** Display label for aggregate stock status (backend source of truth) */
  aggregateStockStatusLabel: string;
  /** CSS class for aggregate stock status badge (backend source of truth) */
  aggregateStockStatusCssClass: string;
  defaultPackageConfigurations: ProductPackageDto[];

  description: string | null;

  // SEO
  metaDescription: string | null;
  pageTitle: string | null;
  noIndex: boolean;
  openGraphImage: string | null;
  canonicalUrl: string | null;
  pendingUrlChangeCount?: number;

  taxGroupId: string;
  taxGroupName: string | null;
  productTypeId: string;
  productTypeName: string | null;
  collectionIds: string[];
  warehouseIds: string[];

  productOptions: ProductOptionDto[];
  variants: ProductVariantDto[];

  /** Available shipping options from assigned warehouses with exclusion status */
  availableShippingOptions: ShippingOptionExclusionDto[];

  /** Element Type property values as { propertyAlias: value } */
  elementProperties?: Record<string, unknown>;

  /** Alias of the selected Element Type for custom product properties */
  elementTypeAlias?: string | null;

  /** The view alias used to render this product (e.g., "Gallery" -> ~/Views/Products/Gallery.cshtml) */
  viewAlias?: string | null;

  /** Publishing lifecycle status (Draft=0, Active=10, Archived=20) */
  status?: ProductStatus;
  /** Optional scheduled UTC publish date */
  publishAtUtc?: string | null;
  /** Optional scheduled UTC unpublish date */
  unpublishAtUtc?: string | null;
  /** Whether this product is a recurring subscription product */
  isSubscriptionProduct?: boolean;
  /** Subscription billing interval (Daily=1, Weekly=7, Monthly=30, Yearly=365) */
  subscriptionBillingInterval?: 1 | 7 | 30 | 365 | null;
  /** Subscription billing interval count */
  subscriptionBillingIntervalCount?: number | null;
  /** Subscription free trial days */
  subscriptionTrialDays?: number | null;
  /** Optional pre-configured Stripe Price ID override */
  stripePriceId?: string | null;
  /** Optional pre-configured PayPal Plan ID override */
  payPalPlanId?: string | null;
  /** Optional pre-configured Braintree Plan ID */
  braintreePlanId?: string | null;
}

export interface ProductOptionDto {
  id: string;
  name: string;
  alias: string | null;
  sortOrder: number;
  optionTypeAlias: string | null;
  optionUiAlias: string | null;
  isVariant: boolean;
  isMultiSelect: boolean;
  isRequired: boolean;
  inputType?: OptionInputType;
  maxLength?: number | null;
  validationRegex?: string | null;
  allowedFileExtensions?: string[] | null;
  maxFileSizeBytes?: number | null;
  values: ProductOptionValueDto[];
}

export interface ProductOptionValueDto {
  id: string;
  name: string;
  fullName: string | null;
  sortOrder: number;
  hexValue: string | null;
  mediaKey: string | null;
  priceAdjustment: number;
  costAdjustment: number;
  skuSuffix: string | null;
  /** Additional weight in kg for add-on shipping calculations */
  weightKg: number | null;
}

export interface ProductVariantDto {
  id: string;
  productRootId: string;
  default: boolean;
  /** Whether this variant can be set as the default - calculated by backend (single source of truth) */
  canBeDefault: boolean;
  name: string | null;
  sku: string | null;
  gtin: string | null;
  supplierSku: string | null;
  price: number;
  costOfGoods: number;
  onSale: boolean;
  previousPrice: number | null;
  saleStartUtc?: string | null;
  saleEndUtc?: string | null;
  saleStatus?: "None" | "Scheduled" | "Active" | "Ended";
  availableForPurchase: boolean;
  canPurchase: boolean;
  images: string[];
  excludeRootProductImages: boolean;
  url: string | null;
  variantOptionsKey: string | null;

  // HS Code for customs/tariff classification
  hsCode: string | null;

  // Package configurations (inherits from root if empty)
  packageConfigurations: ProductPackageDto[];

  // Shopping Feed
  shoppingFeedTitle: string | null;
  shoppingFeedDescription: string | null;
  shoppingFeedColour: string | null;
  shoppingFeedMaterial: string | null;
  shoppingFeedSize: string | null;
  shoppingFeedBrand: string | null;
  shoppingFeedCondition: string | null;
  shoppingFeedWidth: string | null;
  shoppingFeedHeight: string | null;
  removeFromFeed: boolean;

  // Stock
  /** Total available stock across all warehouses (sum of AvailableStock per warehouse) */
  totalStock: number;
  /** Total reserved stock across all warehouses (sum of ReservedStock per warehouse) */
  totalReservedStock: number;
  /** Total backordered units across all warehouses */
  totalBackorderedStock?: number;
  /** True when at least one tracked warehouse allows backorders for this variant */
  allowsBackorder?: boolean;
  /** Marks this variant as a pre-order item */
  isPreOrder?: boolean;
  /** Optional expected release / ship date (ISO UTC string) */
  expectedReleaseDateUtc?: string | null;
  /** Stock status classification calculated by backend - use this instead of comparing totalStock to threshold locally */
  stockStatus: StockStatus;
  /** Display label for stock status (backend source of truth) */
  stockStatusLabel: string;
  /** CSS class for stock status badge (backend source of truth) */
  stockStatusCssClass: string;
  warehouseStock: VariantWarehouseStockDto[];

  // Shipping exclusions
  shippingRestrictionMode: ShippingRestrictionMode;
  excludedShippingOptionIds: string[];
}

/** Shipping restriction mode enum */
export type ShippingRestrictionMode = 'None' | 'AllowList' | 'ExcludeList';

/** Shipping option with exclusion status for product editing UI */
export interface ShippingOptionExclusionDto {
  id: string;
  name?: string;
  warehouseName?: string;
  providerKey?: string;
  daysFrom?: number;
  daysTo?: number;
  isNextDay?: boolean;
  fixedCost?: number | null;
  destinationSummary?: string | null;
  isEnabled?: boolean;
  /** True when ALL variants have this option excluded */
  isExcluded: boolean;
  /** True when SOME (but not all) variants have this excluded - show indeterminate checkbox */
  isPartiallyExcluded: boolean;
  /** Number of variants that have this option excluded */
  excludedVariantCount: number;
  /** Total number of variants for this product */
  totalVariantCount: number;
}

/** Request to update shipping exclusions */
export interface UpdateShippingExclusionsDto {
  excludedShippingOptionIds: string[];
}

/** Request to exclude or allow single shipping options; options that are not named keep their setting */
export interface ChangeShippingExclusionsDto {
  /** Leave out to change every variant */
  variantId?: string;
  excludeShippingOptionIds: string[];
  allowShippingOptionIds: string[];
}

export interface VariantWarehouseStockDto {
  warehouseId: string;
  warehouseName: string | null;
  /** Total stock in this warehouse (raw value) */
  stock: number;
  /** Stock reserved for pending orders */
  reservedStock: number;
  /** Available stock for new orders (stock - reservedStock) - use this for display and validation */
  availableStock: number;
  reorderPoint: number | null;
  reorderQuantity: number | null;
  trackStock: boolean;
  allowBackorder?: boolean;
  backorderLimit?: number | null;
  backorderedQuantity?: number;
  /** Stock status classification calculated by backend - use this instead of comparing availableStock to threshold locally */
  stockStatus: StockStatus;
  /** Display label for stock status (backend source of truth) */
  stockStatusLabel: string;
  /** CSS class for stock status badge (backend source of truth) */
  stockStatusCssClass: string;
}

export interface ProductOptionSettingsDto {
  optionTypeAliases: string[];
  optionUiAliases: string[];
  maxProductOptions: number;
  maxOptionValuesPerOption: number;
}

export interface DescriptionEditorSettingsDto {
  dataTypeKey: string | null;
  propertyEditorUiAlias: string;
}

// Request types
export interface CreateProductRootDto {
  rootName: string;
  googleShoppingFeedCategory?: string;
  vendor?: string | null;
  tags?: string[];
  shoppingFeedBrand?: string;
  shoppingFeedCondition?: string;
  taxGroupId: string;
  productTypeId: string;
  collectionIds?: string[];
  warehouseIds?: string[];
  rootImages?: string[];
  isDigitalProduct: boolean;
  digitalDeliveryMethod?: string;
  digitalFileIds?: string[];
  downloadLinkExpiryDays?: number;
  maxDownloadsPerLink?: number;
  /** Alias of the selected Element Type for custom product properties */
  elementTypeAlias?: string | null;
  /** Element Type property values as { propertyAlias: value } */
  elementProperties?: Record<string, unknown>;
  /** Whether this product is a recurring subscription product */
  isSubscriptionProduct?: boolean;
  /** Subscription billing interval (Daily=1, Weekly=7, Monthly=30, Yearly=365) */
  subscriptionBillingInterval?: 1 | 7 | 30 | 365 | null;
  /** Subscription billing interval count */
  subscriptionBillingIntervalCount?: number | null;
  /** Subscription free trial days */
  subscriptionTrialDays?: number | null;
  /** Optional pre-configured Stripe Price ID override */
  stripePriceId?: string | null;
  /** Optional pre-configured PayPal Plan ID override */
  payPalPlanId?: string | null;
  /** Optional pre-configured Braintree Plan ID */
  braintreePlanId?: string | null;
  /** Publishing status (Active when left out) */
  status?: ProductRootDetailDto["status"];
  publishAtUtc?: string | null;
  unpublishAtUtc?: string | null;
  description?: string | null;
  /** URL path of the product page (generated from the name when left out) */
  rootUrl?: string | null;
  pageTitle?: string | null;
  metaDescription?: string | null;
  canonicalUrl?: string | null;
  noIndex?: boolean;
  openGraphImage?: string | null;
  viewAlias?: string | null;
  defaultVariant: CreateVariantDto;
}

export interface CreateVariantDto {
  name?: string;
  sku?: string;
  price: number;
  costOfGoods: number;
  trackStock?: boolean;
  initialStock?: number;
}

export interface UpdateProductRootDto {
  rootName?: string;
  rootImages?: string[];
  rootUrl?: string;
  googleShoppingFeedCategory?: string;
  vendor?: string | null;
  clearVendor?: boolean;
  tags?: string[];
  shoppingFeedBrand?: string;
  shoppingFeedCondition?: string;
  isDigitalProduct?: boolean;
  digitalDeliveryMethod?: string;
  digitalFileIds?: string[];
  downloadLinkExpiryDays?: number;
  maxDownloadsPerLink?: number;
  taxGroupId?: string;
  productTypeId?: string;
  collectionIds?: string[];
  warehouseIds?: string[];
  description?: string;
  metaDescription?: string;
  pageTitle?: string;
  noIndex?: boolean;
  openGraphImage?: string;
  canonicalUrl?: string;
  defaultPackageConfigurations?: ProductPackageDto[];
  /** Element Type property values as { propertyAlias: value } */
  elementProperties?: Record<string, unknown>;
  /** Alias of the selected Element Type for custom product properties */
  elementTypeAlias?: string | null;
  /** The view alias used to render this product (e.g., "Gallery" -> ~/Views/Products/Gallery.cshtml) */
  viewAlias?: string | null;
  /** Optional publishing lifecycle status update (Draft=0, Active=10, Archived=20) */
  status?: ProductStatus;
  /** Optional scheduled UTC publish date update */
  publishAtUtc?: string | null;
  /** When true, clears PublishAtUtc */
  clearPublishAtUtc?: boolean;
  /** Optional scheduled UTC unpublish date update */
  unpublishAtUtc?: string | null;
  /** When true, clears UnpublishAtUtc */
  clearUnpublishAtUtc?: boolean;
  /** Optional subscription product toggle */
  isSubscriptionProduct?: boolean;
  /** Optional subscription billing interval (Daily=1, Weekly=7, Monthly=30, Yearly=365) */
  subscriptionBillingInterval?: 1 | 7 | 30 | 365 | null;
  /** Optional subscription billing interval count */
  subscriptionBillingIntervalCount?: number | null;
  /** Optional subscription free trial days */
  subscriptionTrialDays?: number | null;
  /** Optional pre-configured Stripe Price ID override */
  stripePriceId?: string | null;
  /** Optional pre-configured PayPal Plan ID override */
  payPalPlanId?: string | null;
  /** Optional pre-configured Braintree Plan ID */
  braintreePlanId?: string | null;
}

export interface UpdateVariantDto {
  default?: boolean;
  name?: string;
  sku?: string;
  gtin?: string;
  supplierSku?: string;
  price?: number;
  costOfGoods?: number;
  onSale?: boolean;
  previousPrice?: number;
  clearPreviousPrice?: boolean;
  saleStartUtc?: string | null;
  clearSaleStartUtc?: boolean;
  saleEndUtc?: string | null;
  clearSaleEndUtc?: boolean;
  availableForPurchase?: boolean;
  canPurchase?: boolean;
  images?: string[];
  excludeRootProductImages?: boolean;
  url?: string;
  hsCode?: string;
  packageConfigurations?: ProductPackageDto[];
  shoppingFeedTitle?: string;
  shoppingFeedDescription?: string;
  shoppingFeedColour?: string;
  shoppingFeedMaterial?: string;
  shoppingFeedSize?: string;
  shoppingFeedBrand?: string;
  shoppingFeedCondition?: string;
  shoppingFeedWidth?: string;
  shoppingFeedHeight?: string;
  removeFromFeed?: boolean;
  isPreOrder?: boolean;
  expectedReleaseDateUtc?: string | null;
  clearExpectedReleaseDateUtc?: boolean;
  warehouseStock?: UpdateWarehouseStockDto[];
}

/** A stock figure that was not saved because the live figure moved after the page loaded it. */
export interface StockConflictDto {
  variantId: string;
  warehouseId: string;
  expectedStock: number;
  liveStock: number;
}

/** Only the values that are present change; anything left out keeps its current value. */
export interface UpdateWarehouseStockDto {
  warehouseId: string;
  stock?: number;
  /** The figure the user was looking at when editing stock; the server refuses the save if stock has moved since */
  expectedStock?: number;
  reorderPoint?: number | null;
  trackStock?: boolean;
  allowBackorder?: boolean;
  backorderLimit?: number | null;
  clearBackorderLimit?: boolean;
}

export interface SaveProductOptionDto {
  id?: string;
  name: string;
  alias?: string;
  sortOrder: number;
  optionTypeAlias?: string;
  optionUiAlias?: string;
  isVariant: boolean;
  isMultiSelect: boolean;
  isRequired: boolean;
  inputType?: OptionInputType;
  maxLength?: number | null;
  validationRegex?: string | null;
  allowedFileExtensions?: string[] | null;
  maxFileSizeBytes?: number | null;
  values: SaveOptionValueDto[];
}

export interface SaveOptionValueDto {
  id?: string;
  name: string;
  sortOrder: number;
  hexValue?: string;
  mediaKey?: string;
  priceAdjustment: number;
  costAdjustment: number;
  skuSuffix?: string;
  /** Additional weight in kg for add-on shipping calculations */
  weightKg?: number;
}

export interface ProductPageDto {
  items: ProductListItemDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
}

export interface ProductListParams {
  page?: number;
  pageSize?: number;
  search?: string;
  vendor?: string;
  tag?: string;
  productTypeId?: string;
  productTypeIds?: string[];
  collectionId?: string;
  collectionIds?: string[];
  filterValueIds?: string[];
  availability?: "all" | "available" | "unavailable";
  stockStatus?: "all" | "in-stock" | "low-stock" | "out-of-stock";
  status?: "all" | "draft" | "active" | "archived";
  sortBy?: string;
  sortDir?: string;
  ignoreStoreCatalogFilter?: boolean;
}

export interface ProductTypeDto {
  id: string;
  name: string;
  alias: string | null;
}

export type CollectionType = "Manual" | "Automated";

export type CollectionRuleMatchMode = "All" | "Any";

export type CollectionSortOrder =
  | "Featured"
  | "BestSelling"
  | "TitleAsc"
  | "TitleDesc"
  | "PriceAsc"
  | "PriceDesc"
  | "Newest"
  | "Oldest";

export type CollectionRuleField =
  | "Price"
  | "CompareAtPrice"
  | "OnSale"
  | "InStock"
  | "Tag"
  | "Vendor"
  | "ProductType"
  | "Title"
  | "DateCreated";

export type CollectionRuleOperator =
  | "Equals"
  | "NotEquals"
  | "GreaterThan"
  | "LessThan"
  | "Contains"
  | "StartsWith";

export interface CollectionRuleDto {
  field: CollectionRuleField;
  operator: CollectionRuleOperator;
  value: string;
}

export interface ProductCollectionDto {
  id: string;
  name: string;
  slug?: string | null;
  description?: string | null;
  imageMediaKey?: string | null;
  imageUrl?: string | null;
  defaultSortOrder?: CollectionSortOrder;
  collectionType?: CollectionType;
  ruleMatchMode?: CollectionRuleMatchMode;
  ruleCount?: number;
  lastEvaluatedAtUtc?: string | null;
  productCount: number;
}

export interface ProductCollectionDetailDto {
  id: string;
  name: string;
  slug?: string | null;
  description?: string | null;
  imageMediaKey?: string | null;
  imageUrl?: string | null;
  pageTitle?: string | null;
  metaDescription?: string | null;
  noIndex: boolean;
  defaultSortOrder: CollectionSortOrder;
  collectionType: CollectionType;
  ruleMatchMode: CollectionRuleMatchMode;
  rules: CollectionRuleDto[];
  productCount: number;
  lastEvaluatedAtUtc?: string | null;
  dateCreatedUtc?: string | null;
  dateUpdatedUtc?: string | null;
}

export interface CreateProductCollectionDto {
  name: string;
  slug?: string | null;
  description?: string | null;
  imageMediaKey?: string | null;
  pageTitle?: string | null;
  metaDescription?: string | null;
  noIndex?: boolean;
  defaultSortOrder?: CollectionSortOrder;
  collectionType?: CollectionType;
  ruleMatchMode?: CollectionRuleMatchMode;
  rules?: CollectionRuleDto[] | null;
}

export interface UpdateProductCollectionDto {
  name: string;
  slug?: string | null;
  description?: string | null;
  imageMediaKey?: string | null;
  clearImage?: boolean;
  pageTitle?: string | null;
  metaDescription?: string | null;
  noIndex?: boolean;
  defaultSortOrder?: CollectionSortOrder;
  collectionType?: CollectionType;
  ruleMatchMode?: CollectionRuleMatchMode;
  rules?: CollectionRuleDto[] | null;
}

export interface CollectionProductItemDto {
  productRootId: string;
  rootName: string;
  rootUrl?: string | null;
  sku?: string | null;
  imageUrl?: string | null;
  minPrice: number;
  maxPrice: number;
  formattedPriceRange: string;
  status: ProductStatus;
  statusLabel: string;
  statusCssClass: string;
  vendor?: string | null;
  productTypeName?: string | null;
  variantCount: number;
  inStock: boolean;
  onSale: boolean;
  sortOrder: number;
  isAutomatic: boolean;
}

export interface CollectionProductsPageDto {
  items: CollectionProductItemDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface CollectionProductMutationResultDto {
  affectedCount: number;
  totalProductCount: number;
}

export interface PreviewSmartCollectionRulesDto {
  ruleMatchMode: CollectionRuleMatchMode;
  rules: CollectionRuleDto[];
  maxSampleItems?: number;
}

export interface SmartCollectionPreviewResultDto {
  matchingCount: number;
  sampleProducts: CollectionProductItemDto[];
  validationErrors: string[];
}

export interface SmartCollectionRefreshResultDto {
  collectionId: string;
  addedCount: number;
  removedCount: number;
  totalProductCount: number;
  evaluatedAtUtc: string;
}

export type ProductColumnKey =
  | "select"
  | "rootName"
  | "productType"
  | "sku"
  | "price"
  | "status"
  | "purchaseable"
  | "variants"
  | "warnings";

export type ProductSortBy = "name" | "price" | "datecreated" | "dateupdated" | "popularity";
export type ProductSortDir = "asc" | "desc";

export const PRODUCT_COLUMN_LABELS: Record<ProductColumnKey, string> = {
  select: "",
  rootName: "Product",
  productType: "Type",
  sku: "SKU",
  price: "Price",
  status: "Status",
  purchaseable: "Availability",
  variants: "Variants",
  warnings: "",
};

export const DEFAULT_PRODUCT_COLUMNS: ProductColumnKey[] = [
  "rootName",
  "sku",
  "price",
  "purchaseable",
  "variants",
];

// ============================================
// Product Table Event Types
// ============================================

/** Event detail for product click */
export interface ProductClickEventDetail {
  productId: string;
  product: ProductListItemDto;
}

/** Event detail for selection change */
export interface ProductSelectionChangeEventDetail {
  selectedIds: string[];
}

/** Event detail for sort change */
export interface ProductSortChangeEventDetail {
  sortBy: ProductSortBy;
  sortDir: ProductSortDir;
}

// ============================================
// Catalog Ops DTOs (Tags, Cloning, Bulk Edit)
// ============================================

export interface ProductTagDto {
  id: string;
  name: string;
  normalizedName: string;
  productCount: number;
}

export interface CloneProductDto {
  newRootName?: string | null;
  skuSuffix?: string | null;
  zeroStock?: boolean;
  copyMedia?: boolean;
  copyCollections?: boolean;
  copyTags?: boolean;
  copyFilters?: boolean;
  copyPackages?: boolean;
}

/** Matches C# BulkPriceAdjustmentMode enum */
export type BulkPriceAdjustmentMode = 0 | 10 | 20 | 30 | 40;

export const BULK_PRICE_ADJUSTMENT_MODES = {
  setFixed: 0 as BulkPriceAdjustmentMode,
  increaseAmount: 10 as BulkPriceAdjustmentMode,
  decreaseAmount: 20 as BulkPriceAdjustmentMode,
  increasePercent: 30 as BulkPriceAdjustmentMode,
  decreasePercent: 40 as BulkPriceAdjustmentMode,
} as const;

/** Matches C# BulkCompareAtPriceMode enum */
export type BulkCompareAtPriceMode = 0 | 10 | 20 | 30 | 40 | 50 | 60;

export const BULK_COMPARE_AT_MODES = {
  clear: 0 as BulkCompareAtPriceMode,
  setFixed: 10 as BulkCompareAtPriceMode,
  increaseAmount: 20 as BulkCompareAtPriceMode,
  decreaseAmount: 30 as BulkCompareAtPriceMode,
  increasePercent: 40 as BulkCompareAtPriceMode,
  decreasePercent: 50 as BulkCompareAtPriceMode,
  setFromCurrentPrice: 60 as BulkCompareAtPriceMode,
} as const;

export interface BulkPriceAdjustmentDto {
  mode: BulkPriceAdjustmentMode;
  value: number;
}

export interface BulkCompareAtPriceAdjustmentDto {
  mode: BulkCompareAtPriceMode;
  value?: number | null;
  setOnSale?: boolean | null;
}

export interface BulkEditProductsDto {
  productRootIds: string[];
  status?: ProductStatus | null;
  taxGroupId?: string | null;
  vendor?: string | null;
  clearVendor?: boolean;
  priceAdjustment?: BulkPriceAdjustmentDto | null;
  compareAtPriceAdjustment?: BulkCompareAtPriceAdjustmentDto | null;
  addTags?: string[] | null;
  removeTags?: string[] | null;
  addCollectionIds?: string[] | null;
  removeCollectionIds?: string[] | null;
  addWarehouseIds?: string[] | null;
  removeWarehouseIds?: string[] | null;
}

export interface BulkEditProductsResultDto {
  processedRootCount: number;
  updatedVariantCount: number;
  skippedCount: number;
  /** Products whose past publish or unpublish date was removed by the status change */
  removedScheduleDateCount: number;
  errors: string[];
}
