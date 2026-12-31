// Product SEO, URL Change History, Redirects & Virtual XML Sitemap DTOs
// Mirrors C# Merchello.Core.Seo.Dtos identically (PascalCase <-> camelCase).

/** Matches C# ProductUrlChangeKind: RootUrl=0, LocalizedUrl=10, VariantUrl=20 */
export type ProductUrlChangeKind = 0 | 10 | 20;

/** Matches C# ProductUrlChangeResolution: Pending=0, RedirectActive=10, Dismissed=20 */
export type ProductUrlChangeResolution = 0 | 10 | 20;

export interface ProductUrlHistoryItemDto {
  id: string;
  productRootId: string;
  productName: string | null;
  currentRootUrl: string | null;
  productId: string | null;
  culture: string | null;
  previousPath: string;
  newPath: string;
  changeKind: ProductUrlChangeKind | string;
  changeKindLabel: string;
  resolution: ProductUrlChangeResolution | string;
  resolutionLabel: string;
  resolutionCssClass: string;
  urlRedirectId: string | null;
  activeRedirectStatusCode: number | null;
  activeRedirectTargetPath: string | null;
  changedBy: string | null;
  dateChangedUtc: string;
  resolvedAtUtc: string | null;
  resolvedBy: string | null;
}

export interface ProductUrlHistoryPageDto {
  items: ProductUrlHistoryItemDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface UrlRedirectDto {
  id: string;
  storeId: string | null;
  culture: string | null;
  sourcePath: string;
  targetPath: string;
  statusCode: number;
  productRootId: string | null;
  productName: string | null;
  isFromHistory: boolean;
  createdBy: string | null;
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
}

export interface UrlRedirectListItemDto {
  id: string;
  storeId: string | null;
  culture: string | null;
  sourcePath: string;
  targetPath: string;
  statusCode: number;
  productRootId: string | null;
  productName: string | null;
  isFromHistory: boolean;
  createdBy: string | null;
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
}

export interface UrlRedirectPageDto {
  items: UrlRedirectListItemDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface CreateUrlRedirectDto {
  sourcePath: string;
  targetPath: string;
  statusCode: number;
  culture?: string | null;
  productRootId?: string | null;
}

export interface UpdateUrlRedirectDto {
  sourcePath: string;
  targetPath: string;
  statusCode: number;
  culture?: string | null;
  productRootId?: string | null;
}

export interface ActivateRedirectFromHistoryDto {
  statusCode: number;
  targetPath?: string | null;
}

export interface UrlRedirectCsvImportResultDto {
  createdCount: number;
  updatedCount: number;
  skippedCount: number;
  errorCount: number;
  notProcessedCount: number;
  errors: string[];
}

export interface ProductSitemapSummaryDto {
  sitemapUrl: string;
  storePathPrefix: string;
  indexedProductCount: number;
  totalUrlCount: number;
  excludedDraftOrArchivedCount: number;
  excludedNoIndexCount: number;
  excludedScheduledCount: number;
  excludedMissingUrlCount: number;
  pageCount: number;
  maxUrlsPerSitemap: number;
  isIndexPaginated: boolean;
  lastModifiedUtc: string | null;
}

export interface UrlRedirectQueryParams {
  search?: string;
  productRootId?: string;
  culture?: string;
  statusCode?: number;
  isFromHistory?: boolean;
  page?: number;
  pageSize?: number;
}

export interface ProductUrlHistoryQueryParams {
  resolution?: ProductUrlChangeResolution | "";
  productRootId?: string;
  search?: string;
  page?: number;
  pageSize?: number;
}
