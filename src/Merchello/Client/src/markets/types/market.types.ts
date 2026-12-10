import { lookupLocalizedTerm } from "@localization/utils/localize.js";

export type MarketRoundingRule = 0 | 10 | 20 | 30 | "None" | "NearestWhole" | "Dot99" | "Dot95";
export type PriceListAssignmentType = 0 | 10 | 20 | "Market" | "CustomerSegment" | "MemberGroup";

export interface MarketDto {
  id: string;
  storeId?: string | null;
  name: string;
  alias: string;
  currencyCode: string;
  defaultCulture?: string | null;
  pricesIncludeTax?: boolean | null;
  shippingPricesIncludeTax?: boolean | null;
  percentageAdjustment: number;
  roundingRule: MarketRoundingRule;
  isDefault: boolean;
  isActive: boolean;
  sortOrder: number;
  countryCodes: string[];
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
}

export interface CreateMarketDto {
  name: string;
  alias?: string | null;
  currencyCode: string;
  defaultCulture?: string | null;
  pricesIncludeTax?: boolean | null;
  shippingPricesIncludeTax?: boolean | null;
  percentageAdjustment: number;
  roundingRule: number;
  isDefault: boolean;
  isActive: boolean;
  sortOrder: number;
  countryCodes: string[];
}

export interface UpdateMarketDto {
  name: string;
  currencyCode: string;
  defaultCulture?: string | null;
  pricesIncludeTax?: boolean | null;
  shippingPricesIncludeTax?: boolean | null;
  percentageAdjustment: number;
  roundingRule: number;
  isDefault: boolean;
  isActive: boolean;
  sortOrder: number;
  countryCodes: string[];
}

export interface PriceListAssignmentDto {
  id?: string;
  assignmentType: PriceListAssignmentType;
  marketId?: string | null;
  customerSegmentId?: string | null;
  memberGroupKey?: string | null;
  memberGroupName?: string | null;
}

export interface PriceListEntryDto {
  id: string;
  priceListId: string;
  productId: string;
  productName?: string | null;
  productSku?: string | null;
  currencyCode: string;
  price: number;
  compareAtPrice?: number | null;
  minQuantity: number;
  pricesIncludeTax?: boolean | null;
}

export interface UpsertPriceListEntryDto {
  productId: string;
  currencyCode?: string | null;
  price: number;
  compareAtPrice?: number | null;
  minQuantity: number;
  pricesIncludeTax?: boolean | null;
}

export interface PriceListDto {
  id: string;
  storeId?: string | null;
  name: string;
  alias: string;
  currencyCode: string;
  pricesIncludeTax?: boolean | null;
  priority: number;
  isActive: boolean;
  startsAtUtc?: string | null;
  endsAtUtc?: string | null;
  assignments: PriceListAssignmentDto[];
  entries: PriceListEntryDto[];
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
}

export interface CreatePriceListDto {
  name: string;
  alias?: string | null;
  currencyCode: string;
  pricesIncludeTax?: boolean | null;
  priority: number;
  isActive: boolean;
  startsAtUtc?: string | null;
  endsAtUtc?: string | null;
  assignments: PriceListAssignmentDto[];
}

export interface UpdatePriceListDto {
  name: string;
  currencyCode: string;
  pricesIncludeTax?: boolean | null;
  priority: number;
  isActive: boolean;
  startsAtUtc?: string | null;
  endsAtUtc?: string | null;
  assignments: PriceListAssignmentDto[];
}

export function toNumericRoundingRule(rule: MarketRoundingRule | number | undefined): number {
  if (typeof rule === "number") return rule;
  switch (rule) {
    case "NearestWhole":
      return 10;
    case "Dot99":
      return 20;
    case "Dot95":
      return 30;
    default:
      return 0;
  }
}

export function formatRoundingRuleLabel(rule: MarketRoundingRule | number | undefined): string {
  switch (toNumericRoundingRule(rule)) {
    case 10:
      return lookupLocalizedTerm("merchelloMarkets_roundingNearestWhole") ?? "Nearest Whole (e.g. 20.00)";
    case 20:
      return lookupLocalizedTerm("merchelloMarkets_roundingDot99") ?? ".99 Psychological (e.g. 19.99)";
    case 30:
      return lookupLocalizedTerm("merchelloMarkets_roundingDot95") ?? ".95 Psychological (e.g. 19.95)";
    default:
      return lookupLocalizedTerm("merchelloMarkets_roundingNone") ?? "None (Exact)";
  }
}

export function toNumericAssignmentType(type: PriceListAssignmentType | number | undefined): number {
  if (typeof type === "number") return type;
  switch (type) {
    case "CustomerSegment":
      return 10;
    case "MemberGroup":
      return 20;
    default:
      return 0;
  }
}

export function formatAssignmentTypeLabel(type: PriceListAssignmentType | number | undefined): string {
  switch (toNumericAssignmentType(type)) {
    case 10:
      return lookupLocalizedTerm("merchelloMarkets_assignmentCustomerSegment") ?? "Customer Segment";
    case 20:
      return lookupLocalizedTerm("merchelloMarkets_assignmentMemberGroup") ?? "Member Group";
    default:
      return lookupLocalizedTerm("merchelloMarkets_assignmentMarket") ?? "Market";
  }
}

export interface GrossVatPreviewResult {
  catalogPrice: number;
  taxRatePercent: number;
  netPrice: number;
  taxAmount: number;
  grossTotal: number;
  b2bTaxExemptTotal: number;
}

/**
 * Pure calculator mirroring Merchello.Core's TaxCalculationService gross VAT back-out formula:
 * Net = Round(Gross / (1 + rate / 100), 2), Tax = Gross - Net (so Net + Tax === Gross to the penny).
 */
export function calculateGrossVatPreview(
  catalogPrice: number,
  taxRatePercent: number,
  pricesIncludeTax: boolean,
): GrossVatPreviewResult {
  const safePrice = Number.isFinite(catalogPrice) && catalogPrice >= 0 ? catalogPrice : 0;
  const safeRate = Number.isFinite(taxRatePercent) && taxRatePercent >= 0 ? taxRatePercent : 0;
  const round2 = (n: number) => Math.round((n + Number.EPSILON) * 100) / 100;

  if (!pricesIncludeTax) {
    const netPrice = round2(safePrice);
    const taxAmount = round2(netPrice * (safeRate / 100));
    return {
      catalogPrice: safePrice,
      taxRatePercent: safeRate,
      netPrice,
      taxAmount,
      grossTotal: round2(netPrice + taxAmount),
      b2bTaxExemptTotal: netPrice,
    };
  }

  const grossTotal = round2(safePrice);
  const netPrice = safeRate > 0 ? round2(grossTotal / (1 + safeRate / 100)) : grossTotal;
  const taxAmount = round2(grossTotal - netPrice);
  return {
    catalogPrice: safePrice,
    taxRatePercent: safeRate,
    netPrice,
    taxAmount,
    grossTotal,
    b2bTaxExemptTotal: netPrice,
  };
}
