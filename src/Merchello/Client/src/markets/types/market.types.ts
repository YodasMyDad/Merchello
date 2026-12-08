export type MarketRoundingRule = 0 | 1 | 2 | 3 | "None" | "NearestWhole" | "Dot99" | "Dot95";
export type PriceListAssignmentType = 0 | 1 | 2 | "Market" | "CustomerSegment" | "MemberGroup";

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

export function toNumericRoundingRule(rule: MarketRoundingRule | undefined): number {
  if (typeof rule === "number") return rule;
  switch (rule) {
    case "NearestWhole":
      return 1;
    case "Dot99":
      return 2;
    case "Dot95":
      return 3;
    default:
      return 0;
  }
}

export function formatRoundingRuleLabel(rule: MarketRoundingRule | undefined): string {
  switch (toNumericRoundingRule(rule)) {
    case 1:
      return "Nearest Whole (e.g. 20.00)";
    case 2:
      return ".99 Psychological (e.g. 19.99)";
    case 3:
      return ".95 Psychological (e.g. 19.95)";
    default:
      return "None (Exact)";
  }
}

export function toNumericAssignmentType(type: PriceListAssignmentType | undefined): number {
  if (typeof type === "number") return type;
  switch (type) {
    case "CustomerSegment":
      return 1;
    case "MemberGroup":
      return 2;
    default:
      return 0;
  }
}

export function formatAssignmentTypeLabel(type: PriceListAssignmentType | undefined): string {
  switch (toNumericAssignmentType(type)) {
    case 1:
      return "Customer Segment";
    case 2:
      return "Member Group";
    default:
      return "Market";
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
