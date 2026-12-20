/**
 * Product validation utilities.
 * Pure functions for validating product root and variant data.
 */

import type { ProductRootDetailDto, ProductVariantDto } from "@products/types/product.types.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";

// ============================================
// Types
// ============================================

/** Result of a validation operation */
export interface ValidationResult {
  isValid: boolean;
  errors: Record<string, string>;
}

/** Options for product root validation */
export interface ProductRootValidationOptions {
  /** Whether the product is digital (skips warehouse validation) */
  isDigitalProduct?: boolean;
  /** Skips explicit warehouse selection validation (used in Simple Mode where the managed default location is auto-assigned) */
  skipWarehouseValidation?: boolean;
}

// ============================================
// Product Root Validation
// ============================================

/**
 * Validates product root form data.
 * @param data - Partial product root data to validate
 * @param options - Validation options
 * @returns Validation result with field-level errors
 */
export function validateProductRoot(
  data: Partial<ProductRootDetailDto>,
  options: ProductRootValidationOptions = {}
): ValidationResult {
  const errors: Record<string, string> = {};

  // Required: Product name
  if (!data.rootName?.trim()) {
    errors.rootName = lookupLocalizedTerm("merchelloProducts_productNameRequired") ?? "Product name is required";
  }

  // Required: Tax group
  if (!data.taxGroupId) {
    errors.taxGroupId = lookupLocalizedTerm("merchelloProducts_taxGroupRequired") ?? "Tax group is required";
  }

  // Required: Product type
  if (!data.productTypeId) {
    errors.productTypeId = lookupLocalizedTerm("merchelloProducts_productTypeRequired") ?? "Product type is required";
  }

  // Required for physical products in multi-warehouse mode: At least one warehouse
  const isDigital = options.isDigitalProduct ?? data.isDigitalProduct ?? false;
  if (!isDigital && !options.skipWarehouseValidation && (!data.warehouseIds || data.warehouseIds.length === 0)) {
    errors.warehouseIds =
      lookupLocalizedTerm("merchelloProducts_warehouseRequiredForPhysical") ??
      "At least one warehouse is required for physical products";
  }

  // Scheduled unpublish must be after scheduled publish when both are set
  if (data.publishAtUtc && data.unpublishAtUtc) {
    const publishMs = parseUtcTimestamp(data.publishAtUtc);
    const unpublishMs = parseUtcTimestamp(data.unpublishAtUtc);
    if (Number.isFinite(publishMs) && Number.isFinite(unpublishMs) && unpublishMs <= publishMs) {
      errors.unpublishAtUtc =
        lookupLocalizedTerm("merchelloProducts_unpublishAfterPublish") ??
        "Scheduled unpublish date must be after scheduled publish date";
    }
  }

  return {
    isValid: Object.keys(errors).length === 0,
    errors,
  };
}

// ============================================
// Variant Validation
// ============================================

/**
 * Validates product variant form data.
 * @param data - Partial variant data to validate
 * @returns Validation result with field-level errors
 */
export function parseUtcTimestamp(isoString: string | null | undefined): number {
  if (!isoString) return Number.NaN;
  const trimmed = isoString.trim();
  if (!trimmed) return Number.NaN;
  const normalized = /Z$|[+-]\d{2}:\d{2}$/i.test(trimmed) ? trimmed : `${trimmed}Z`;
  return Date.parse(normalized);
}

export function validateVariant(data: Partial<ProductVariantDto>): ValidationResult {
  const errors: Record<string, string> = {};

  // Required: SKU
  if (!data.sku?.trim()) {
    errors.sku = lookupLocalizedTerm("merchelloProducts_skuRequired") ?? "SKU is required";
  }

  // Price must be non-negative
  if ((data.price ?? 0) < 0) {
    errors.price = lookupLocalizedTerm("merchelloProducts_priceMinZero") ?? "Price must be 0 or greater";
  }

  // Cost of goods must be non-negative (if provided)
  if (data.costOfGoods !== undefined && data.costOfGoods < 0) {
    errors.costOfGoods = lookupLocalizedTerm("merchelloProducts_costOfGoodsMinZero") ?? "Cost of goods must be 0 or greater";
  }

  // Previous price must be non-negative (if on sale)
  if (data.onSale && data.previousPrice !== undefined && data.previousPrice !== null && data.previousPrice < 0) {
    errors.previousPrice =
      lookupLocalizedTerm("merchelloProducts_previousPriceMinZero") ?? "Previous price must be 0 or greater";
  }

  // Scheduled sale date & regular price checks
  if (data.onSale) {
    const hasStart = Boolean(data.saleStartUtc);
    const hasEnd = Boolean(data.saleEndUtc);
    if (hasStart && hasEnd) {
      const startMs = parseUtcTimestamp(data.saleStartUtc);
      const endMs = parseUtcTimestamp(data.saleEndUtc);
      if (Number.isFinite(startMs) && Number.isFinite(endMs) && endMs <= startMs) {
        errors.saleEndUtc =
          lookupLocalizedTerm("merchelloProducts_saleEndAfterStart") ??
          "Sale end date must be after sale start date";
      }
    }
    if ((hasStart || hasEnd) && (data.previousPrice === null || data.previousPrice === undefined || data.previousPrice <= (data.price ?? 0))) {
      errors.previousPrice =
        lookupLocalizedTerm("merchelloProducts_scheduledSalePreviousPriceRequired") ??
        "Scheduled sales require a previous (regular) price higher than the sale price";
    }
  }

  return {
    isValid: Object.keys(errors).length === 0,
    errors,
  };
}

// ============================================
// Combined Validation
// ============================================

/**
 * Validates both product root and variant data for single-variant products.
 * @param productData - Product root form data
 * @param variantData - Variant form data
 * @param options - Validation options
 * @returns Combined validation result
 */
export function validateProductWithVariant(
  productData: Partial<ProductRootDetailDto>,
  variantData: Partial<ProductVariantDto>,
  options: ProductRootValidationOptions = {}
): { productResult: ValidationResult; variantResult: ValidationResult; isValid: boolean } {
  const productResult = validateProductRoot(productData, options);
  const variantResult = validateVariant(variantData);

  return {
    productResult,
    variantResult,
    isValid: productResult.isValid && variantResult.isValid,
  };
}

/**
 * Formats validation errors into a user-friendly message.
 * @param productErrors - Whether there are product-level errors
 * @param variantErrors - Whether there are variant-level errors
 * @returns Human-readable error message
 */
export function formatValidationErrorMessage(
  productErrors: boolean,
  variantErrors: boolean
): string | null {
  if (!productErrors && !variantErrors) {
    return null;
  }

  if (productErrors && variantErrors) {
    return (
      lookupLocalizedTerm("merchelloProducts_fixErrorsBothTabs") ??
      "Please fix the errors on the Details and Basic Info tabs before saving"
    );
  }
  if (productErrors) {
    return (
      lookupLocalizedTerm("merchelloProducts_fixErrorsDetailsTab") ??
      "Please fix the errors on the Details tab before saving"
    );
  }
  return (
    lookupLocalizedTerm("merchelloProducts_fixErrorsBasicInfoTab") ??
    "Please fix the errors on the Basic Info tab before saving"
  );
}
