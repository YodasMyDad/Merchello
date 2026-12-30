export enum DataSyncEntityType {
  Products = 0,
  Inventory = 1,
  Customers = 2,
  Orders = 3,
  Shipping = 4,
  Reviews = 5,
}

export enum DataSyncDirection {
  Import = 0,
  Export = 1,
}

export enum DataSyncSessionStatus {
  Uploaded = 0,
  Mapped = 1,
  Validated = 2,
  Committed = 3,
  Expired = 4,
}

export enum DataSyncRunStatus {
  Queued = 0,
  Running = 1,
  Completed = 2,
  CompletedWithErrors = 3,
  Failed = 4,
  Cancelled = 5,
  Reverted = 6,
}

export enum DataSyncIssueSeverity {
  Info = 0,
  Warning = 1,
  Error = 2,
}

export enum DataSyncUpdateMode {
  CreateAndUpdate = 0,
  CreateOnly = 1,
  PatchNonEmpty = 2,
}

export enum DataSyncTaxPriceMode {
  NetExcludingTax = 0,
  GrossIncludingTax = 1,
  AutoDetect = 2,
}

export enum DataSyncUrlMode {
  PreserveSourcePrefix = 0,
  RootHandleWithRedirects = 1,
}

export enum DataSyncInventoryStockSource {
  Available = 0,
  OnHand = 1,
}

export enum DataSyncPaymentReconciliationMode {
  TrustSourceFinancialStatus = 0,
  StrictLedgerBalance = 1,
}

export enum DataSyncMissingEmailPolicy {
  FlagForReview = 0,
  Skip = 1,
  SynthesizePlaceholder = 2,
}

export interface DataSyncTargetFieldDto {
  key: string;
  label: string;
  group: string;
  required: boolean;
  dataType: string;
  maxLength: number | null;
  description: string | null;
}

export interface DataSyncColumnMappingDto {
  sourceHeader: string;
  targetField: string | null;
  confidence: string;
  sampleValues: string[];
}

export interface DataSyncAutoFixSuggestionDto {
  code: string;
  title: string;
  description: string;
  affectedCount: number;
  applied: boolean;
  severity: DataSyncIssueSeverity;
}

export interface DataSyncFileHealthDto {
  detectedEncoding: string;
  hasBom: boolean;
  isValidUtf8: boolean;
  detectedDelimiter: string;
  hasMixedLineEndings: boolean;
  hasNulBytes: boolean;
  replacementCharCount: number;
  mojibakeHitCount: number;
  invisibleUnicodeCount: number;
  leadingApostropheCount: number;
  scientificNotationCount: number;
  widthMismatchRowCount: number;
  unclosedQuoteDetected: boolean;
  duplicateHeaders: string[];
  embeddedShopifyCdnImageCount: number;
  suggestions: DataSyncAutoFixSuggestionDto[];
}

export interface DataSyncCellOverrideDto {
  rowNumber: number;
  columnName: string;
  value: string | null;
}

export interface DataSyncImportOptionsDto {
  updateMode: DataSyncUpdateMode;
  taxPriceMode: DataSyncTaxPriceMode;
  orderTaxMode: DataSyncTaxPriceMode;
  sourceTaxRatePercent: number | null;
  defaultTaxGroupId: string | null;
  urlMode: DataSyncUrlMode;
  urlPrefix: string;
  allowUrlChangeOnUpdate: boolean;
  localizeBodyHtmlImages: boolean;
  localizeReviewPhotos?: boolean;
  continueOnImageFailure: boolean;
  normalizeOptionValues: boolean;
  createMissingProductTypes: boolean;
  createMissingCollections: boolean;
  defaultWarehouseId: string | null;
  locationWarehouseMap: Record<string, string>;
  inventoryStockSource: DataSyncInventoryStockSource;
  syncWarehouseServiceRegions: boolean;
  createMissingWarehouses: boolean;
  missingEmailPolicy: DataSyncMissingEmailPolicy;
  paymentReconciliationMode: DataSyncPaymentReconciliationMode;
  preserveInvoiceNumbers: boolean;
  invoiceNumberPrefixOverride: string | null;
  backfillLineItemCostFromProduct: boolean;
  suppressNotifications: boolean;
  enabledAutoFixes: string[];
}

export interface DataSyncIssueDto {
  id: string;
  runId: string;
  severity: DataSyncIssueSeverity;
  severityLabel: string;
  severityCssClass: string;
  stage: number;
  code: string;
  message: string;
  rowNumber: number | null;
  entityKey: string | null;
  field: string | null;
  rawValue: string | null;
  suggestedValue: string | null;
  autoFixCode: string | null;
  dateCreatedUtc: string;
}

export interface DataSyncIssueGroupDto {
  code: string;
  severity: DataSyncIssueSeverity;
  severityLabel: string;
  severityCssClass: string;
  stage: number;
  field: string | null;
  count: number;
  sampleMessage: string;
  autoFixCode: string | null;
  autoFixLabel: string | null;
  sampleRowNumbers: number[];
}

export interface DataSyncValidationResultDto {
  isValid: boolean;
  totalRows: number;
  distinctEntityCount: number;
  validRowCount: number;
  errorCount: number;
  warningCount: number;
  infoCount: number;
  groups: DataSyncIssueGroupDto[];
  issues: DataSyncIssueDto[];
}

export interface DataSyncUrlPreviewDto {
  handle: string;
  sourceUrl: string;
  targetUrl: string;
}

export interface DataSyncPricePreviewDto {
  sku: string;
  sourcePrice: number;
  /** Includes tax when storePricesIncludeTax of the preview says so. */
  storedNetPrice: number;
  taxRatePercent: number;
}

export interface DataSyncDryRunPreviewDto {
  entityType: DataSyncEntityType;
  willCreateCount: number;
  willUpdateCount: number;
  willSkipCount: number;
  variantCount: number;
  imagesToDownloadCount: number;
  bodyHtmlImagesToLocalizeCount: number;
  newProductTypes: string[];
  newCollections: string[];
  newTaxGroups: string[];
  detectedLocations: string[];
  sampleUrlPreviews: DataSyncUrlPreviewDto[];
  samplePricePreviews: DataSyncPricePreviewDto[];
  storePricesIncludeTax: boolean | null;
  customerLinkRatePercent: number | null;
  autoCreateCustomerCount: number;
  blankEmailCustomerCount: number;
  productLineItemLinkRatePercent: number | null;
  skuMatchedLineItemCount: number;
  legacyTitleMatchedLineItemCount: number;
  unmatchedHistoricalLineItemCount: number;
  detectedOrderTaxMode: string | null;
  taxInclusiveOrderCount: number;
  taxExclusiveOrderCount: number;
  untaxedOrderCount: number;
  fxDriftOrderCount: number;
  openUnfulfilledPaidOrders: string[];
  orderNumberRange: string | null;
  warnings: string[];
  valuesToClear: DataSyncValuesToClearDto[];
  recordsToRemove: DataSyncRecordsToRemoveDto[];
  /** Identifies exactly what this preview shows as cleared or removed. */
  clearFingerprint: string;
  historicalSafetyGuarantees: string[];
}

/** Existing values in one column that blank cells would clear. */
export interface DataSyncValuesToClearDto {
  column: string;
  count: number;
}

export enum DataSyncRemovalKind {
  Variant = 0,
  Picture = 1,
  Rate = 2,
  ExcludedRegion = 3,
}

/** Existing records of one kind that the file does not list. */
export interface DataSyncRecordsToRemoveDto {
  kind: DataSyncRemovalKind;
  count: number;
}

export interface CommitDataSyncSessionDto {
  /** The import only clears existing values and removes existing records when this is true. */
  clearBlankValues: boolean;
  /** The fingerprint of the preview that was on the screen when the person confirmed it. */
  clearFingerprint: string | null;
  /** The fingerprint of the session on the screen. The import does not start when someone changed the session since then. */
  sessionFingerprint: string | null;
}

export interface DataSyncSessionDto {
  id: string;
  entityType: DataSyncEntityType;
  entityTypeLabel: string;
  sourceAdapterAlias: string;
  status: DataSyncSessionStatus;
  originalFileName: string | null;
  fileSizeBytes: number;
  totalRows: number;
  distinctEntityCount: number;
  headers: string[];
  targetFields: DataSyncTargetFieldDto[];
  columnMappings: DataSyncColumnMappingDto[];
  cellOverrides: DataSyncCellOverrideDto[];
  options: DataSyncImportOptionsDto;
  fileHealth: DataSyncFileHealthDto;
  validation: DataSyncValidationResultDto | null;
  dryRunPreview: DataSyncDryRunPreviewDto | null;
  /** Changes when someone changes what the import will do. */
  fingerprint: string;
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
}

export interface DataSyncGridRowDto {
  rowNumber: number;
  entityKey: string | null;
  status: string;
  values: Record<string, string | null>;
  cellIssues: Record<string, DataSyncIssueDto[]>;
}

export interface DataSyncGridPageDto {
  columns: string[];
  items: DataSyncGridRowDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface DataSyncRunSummaryDto {
  createdCount: number;
  updatedCount: number;
  skippedCount: number;
  failedCount: number;
  imagesDownloadedCount: number;
  imagesReusedCount: number;
  bodyHtmlImagesLocalizedCount: number;
  addressesSavedCount: number;
  lineItemsLinkedBySkuCount: number;
  lineItemsLinkedByTitleCount: number;
  lineItemsHistoricalSnapshotCount: number;
  redirectEntriesCount: number;
  revertedRecordCount: number;
  notRevertedRecordCount: number;
  verificationMessage: string | null;
}

export interface DataSyncRunDto {
  id: string;
  sessionId: string | null;
  direction: DataSyncDirection;
  directionLabel: string;
  entityType: DataSyncEntityType;
  entityTypeLabel: string;
  sourceAdapterAlias: string;
  status: DataSyncRunStatus;
  statusLabel: string;
  statusCssClass: string;
  currentStage: number;
  stageMessage: string | null;
  totalItems: number;
  itemsProcessed: number;
  itemsCreated: number;
  itemsUpdated: number;
  itemsSkipped: number;
  itemsFailed: number;
  warningCount: number;
  errorCount: number;
  progressPercent: number;
  requestedByUserName: string | null;
  inputFileName: string | null;
  outputFileName: string | null;
  canCancel: boolean;
  canRevert: boolean;
  hasExportArtifact: boolean;
  hasErrorReport: boolean;
  hasRedirectMap: boolean;
  startedAtUtc: string | null;
  completedAtUtc: string | null;
  revertedAtUtc: string | null;
  dateCreatedUtc: string;
  errorMessage: string | null;
  summary: DataSyncRunSummaryDto | null;
}

export interface DataSyncRunPageDto {
  items: DataSyncRunDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface DataSyncIssuePageDto {
  items: DataSyncIssueDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface DataSyncSourceAdapterDto {
  alias: string;
  displayName: string;
  description: string;
  supportedEntities: DataSyncEntityType[];
  supportsApiPull: boolean;
  supportsExport: boolean;
}

export interface DataSyncMigrationOverviewDto {
  productRootCount: number;
  variantCount: number;
  warehouseCount: number;
  shippingOptionCount?: number;
  customerCount: number;
  customerAddressCount: number;
  pendingActivationCustomerCount?: number;
  totalInvoiceCount: number;
  importedInvoiceCount: number;
  reviewCount?: number;
  storeCurrencyCode: string;
  invoiceNumberPrefix: string;
  isSimpleMode: boolean;
  defaultWarehouseId: string | null;
  activeRun: DataSyncRunDto | null;
  recentRuns: DataSyncRunDto[];
  adapters: DataSyncSourceAdapterDto[];
}

export interface DataSyncMappingPresetDto {
  id: string;
  name: string;
  entityType: DataSyncEntityType;
  sourceAdapterAlias: string;
  columnMappings: DataSyncColumnMappingDto[];
  options: DataSyncImportOptionsDto | null;
  dateUpdatedUtc: string;
}

export interface UpdateDataSyncSessionDto {
  entityType?: DataSyncEntityType;
  sourceAdapterAlias?: string;
  columnMappings?: DataSyncColumnMappingDto[];
  options?: DataSyncImportOptionsDto;
}

export interface PatchDataSyncCellsDto {
  overrides: DataSyncCellOverrideDto[];
}

export interface SaveDataSyncMappingPresetDto {
  name: string;
  entityType: DataSyncEntityType;
  sourceAdapterAlias: string;
  columnMappings: DataSyncColumnMappingDto[];
  options?: DataSyncImportOptionsDto | null;
}

export interface StartDataSyncExportDto {
  entityType: DataSyncEntityType;
  sourceAdapterAlias: string;
  fromDateUtc?: string | null;
  toDateUtc?: string | null;
}

export interface ShopifyGraphQlPullRequestDto {
  storeDomain: string;
  accessToken: string;
  entityType: DataSyncEntityType;
  includeArchived: boolean;
  maxItems?: number | null;
}

export interface DataSyncProgressUpdate {
  runId: string;
  entityType: DataSyncEntityType;
  direction: DataSyncDirection;
  status: DataSyncRunStatus;
  statusLabel: string;
  statusCssClass: string;
  stage: string;
  processedItems: number;
  totalItems: number;
  createdCount: number;
  updatedCount: number;
  skippedCount: number;
  warningCount: number;
  errorCount: number;
  message: string | null;
  timestampUtc: string;
}
