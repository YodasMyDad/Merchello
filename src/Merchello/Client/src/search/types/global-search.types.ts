import type { UmbSearchResultItemModel } from "@umbraco-cms/backoffice/search";
import type { MerchelloGlobalSearchEntityType } from "@search/constants.js";

export interface BackofficeGlobalSearchQueryParams {
  query: string;
  skip?: number;
  take?: number;
  entityTypes?: Array<string>;
}

export interface BackofficeGlobalSearchItemDto {
  id: string;
  entityType: MerchelloGlobalSearchEntityType | string;
  name: string;
  subtitle?: string | null;
  icon: string;
  statusLabel?: string | null;
  statusCssClass?: string | null;
  score: number;
}

export interface BackofficeGlobalSearchResultDto {
  total: number;
  items: Array<BackofficeGlobalSearchItemDto>;
}

export interface MerchelloSearchResultItemModel extends UmbSearchResultItemModel {
  unique: string;
  entityType: MerchelloGlobalSearchEntityType | string;
  name: string;
  href: string;
  subtitle?: string;
  icon: string;
  statusLabel?: string;
  statusCssClass?: string;
}
