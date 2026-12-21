/**
 * Filter Types for Merchello
 */

/** Data transfer object for a product filter group with its filters */
export interface ProductFilterGroupDto {
  id: string;
  name: string;
  sortOrder: number;
  filters: ProductFilterDto[];
}

/** Data transfer object for a product filter */
export interface ProductFilterDto {
  id: string;
  name: string;
  sortOrder: number;
  hexColour: string | null;
  image: string | null;
  filterGroupId: string;
  productCount: number;
}

/** DTO for creating a new filter group */
export interface CreateFilterGroupDto {
  name: string;
}

/** DTO for updating a filter group */
export interface UpdateFilterGroupDto {
  name?: string;
  sortOrder?: number;
}

/** DTO for creating a new filter within a group */
export interface CreateFilterDto {
  name: string;
  hexColour?: string;
  image?: string;
}

/** DTO for updating a filter */
export interface UpdateFilterDto {
  name?: string;
  hexColour?: string | null;
  image?: string | null;
  sortOrder?: number;
}

/** DTO for assigning filters to a product */
export interface AssignFiltersDto {
  filterIds: string[];
}

/** Aggregated filter assignment count for a single filter across a product root's variants */
export interface ProductRootFilterAssignmentDto {
  filterId: string;
  assignedVariantCount: number;
}

/** Aggregated filter assignment summary across all variants of a product root */
export interface ProductRootFiltersSummaryDto {
  productRootId: string;
  totalVariantCount: number;
  filterAssignments: ProductRootFilterAssignmentDto[];
}

/** Delta request for batch-applying or removing filters across variants of a product root */
export interface BatchUpdateProductRootFiltersDto {
  addFilterIds: string[];
  removeFilterIds: string[];
  variantIds?: string[];
}
