import type { VariantBatchEditableField } from "@products/modals/variant-batch-update-modal.token.js";
import type { ProductVariantDto } from "@products/types/product.types.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";

export type SupportedVariantBatchBulkField = Exclude<VariantBatchEditableField, "trackStock">;

export interface ParseVariantBatchBulkValueResult {
  value?: string | number | boolean | null;
  error?: string;
}

export function isVariantBatchBulkFieldSupported(
  field: VariantBatchEditableField,
): field is SupportedVariantBatchBulkField {
  return field !== "trackStock";
}

export function parseVariantBatchBulkValue(
  field: SupportedVariantBatchBulkField,
  rawValue: string | boolean,
): ParseVariantBatchBulkValueResult {
  switch (field) {
    case "price":
      return parseNonNegativeNumber(rawValue, lookupLocalizedTerm("merchelloCommon_price") ?? "Price");
    case "previousPrice":
      return parseNonNegativeNumber(rawValue, lookupLocalizedTerm("merchelloProducts_previousPrice") ?? "Previous Price");
    case "costOfGoods":
      return parseNonNegativeNumber(rawValue, lookupLocalizedTerm("merchelloProducts_costOfGoods") ?? "Cost of goods");
    case "stock":
      return parseNonNegativeInteger(rawValue, lookupLocalizedTerm("merchelloProducts_stock") ?? "Stock");
    case "reorderPoint": {
      const text = typeof rawValue === "string" ? rawValue.trim() : String(rawValue);
      if (text === "") return { value: null };
      return parseNonNegativeInteger(rawValue, lookupLocalizedTerm("merchelloProducts_reorderPoint") ?? "Reorder Point");
    }
    case "onSale":
      return parseBoolean(rawValue, lookupLocalizedTerm("merchelloProducts_onSale") ?? "On Sale");
    case "availableForPurchase":
      return parseBoolean(rawValue, lookupLocalizedTerm("merchelloProducts_visibleOnWebsite") ?? "Visible On Website");
    case "canPurchase":
      return parseBoolean(rawValue, lookupLocalizedTerm("merchelloProducts_allowPurchase") ?? "Allow Purchase");
    case "sku":
    case "gtin":
    case "supplierSku":
    case "hsCode":
      return { value: typeof rawValue === "string" ? rawValue : String(rawValue) };
    default:
      return {
        error: lookupLocalizedTerm("merchelloProducts_bulkApplyNotSupported", field) ?? `Bulk apply is not supported for ${field}.`,
      };
  }
}

export function applyVariantBatchBulkValue(
  variants: ProductVariantDto[],
  field: SupportedVariantBatchBulkField,
  value: string | number | boolean | null,
): ProductVariantDto[] {
  switch (field) {
    case "sku":
      return variants.map((variant) => ({ ...variant, sku: String(value) }));
    case "gtin":
      return variants.map((variant) => ({ ...variant, gtin: String(value) }));
    case "supplierSku":
      return variants.map((variant) => ({ ...variant, supplierSku: String(value) }));
    case "hsCode":
      return variants.map((variant) => ({ ...variant, hsCode: String(value) }));
    case "price":
      return variants.map((variant) => ({ ...variant, price: Number(value) }));
    case "previousPrice":
      return variants.map((variant) => ({ ...variant, previousPrice: Number(value) }));
    case "costOfGoods":
      return variants.map((variant) => ({ ...variant, costOfGoods: Number(value) }));
    case "stock": {
      const nextStock = Math.max(0, Math.floor(Number(value)));
      return variants.map((variant) => ({
        ...variant,
        warehouseStock: (variant.warehouseStock ?? []).map((ws) => ({
          ...ws,
          stock: nextStock,
          availableStock: Math.max(0, nextStock - ws.reservedStock),
        })),
      }));
    }
    case "reorderPoint": {
      const nextReorderPoint = value === null ? null : Math.max(0, Math.floor(Number(value)));
      return variants.map((variant) => ({
        ...variant,
        warehouseStock: (variant.warehouseStock ?? []).map((ws) => ({
          ...ws,
          reorderPoint: nextReorderPoint,
        })),
      }));
    }
    case "onSale":
      return variants.map((variant) => ({ ...variant, onSale: Boolean(value) }));
    case "availableForPurchase":
      return variants.map((variant) => ({ ...variant, availableForPurchase: Boolean(value) }));
    case "canPurchase":
      return variants.map((variant) => ({ ...variant, canPurchase: Boolean(value) }));
    default:
      return variants;
  }
}

function parseNonNegativeInteger(rawValue: string | boolean, fieldLabel: string): ParseVariantBatchBulkValueResult {
  const valueText = typeof rawValue === "string" ? rawValue.trim() : String(rawValue);
  if (!/^-?\d+$/.test(valueText)) {
    return {
      error:
        lookupLocalizedTerm("merchelloProducts_fieldMustBeWholeNumber", fieldLabel) ??
        `${fieldLabel} must be a whole number.`,
    };
  }
  const parsed = Number.parseInt(valueText, 10);
  if (!Number.isFinite(parsed) || parsed < 0) {
    return {
      error:
        lookupLocalizedTerm("merchelloProducts_fieldMustBeNonNegative", fieldLabel) ??
        `${fieldLabel} must be 0 or greater.`,
    };
  }
  return { value: parsed };
}

function parseNonNegativeNumber(rawValue: string | boolean, fieldLabel: string): ParseVariantBatchBulkValueResult {
  const valueText = typeof rawValue === "string" ? rawValue.trim() : String(rawValue);
  const parsed = Number.parseFloat(valueText);

  if (!Number.isFinite(parsed)) {
    return {
      error:
        lookupLocalizedTerm("merchelloProducts_fieldMustBeValidNumber", fieldLabel) ??
        `${fieldLabel} must be a valid number.`,
    };
  }

  if (parsed < 0) {
    return {
      error:
        lookupLocalizedTerm("merchelloProducts_fieldMustBeNonNegative", fieldLabel) ??
        `${fieldLabel} must be 0 or greater.`,
    };
  }

  return { value: parsed };
}

function parseBoolean(rawValue: string | boolean, fieldLabel: string): ParseVariantBatchBulkValueResult {
  if (typeof rawValue === "boolean") {
    return { value: rawValue };
  }

  const normalizedValue = rawValue.trim().toLowerCase();
  if (normalizedValue === "true") {
    return { value: true };
  }

  if (normalizedValue === "false") {
    return { value: false };
  }

  return {
    error:
      lookupLocalizedTerm("merchelloProducts_selectTrueOrFalseForField", fieldLabel) ??
      `Select true or false for ${fieldLabel}.`,
  };
}
