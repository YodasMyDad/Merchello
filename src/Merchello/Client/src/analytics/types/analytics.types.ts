export interface AnalyticsSummaryDto {
  grossSales: number;
  grossSalesChange: number;
  returningCustomerRate: number;
  returningCustomerRateChange: number;
  ordersFulfilled: number;
  ordersFulfilledChange: number;
  totalOrders: number;
  totalOrdersChange: number;
  grossSalesSparkline: number[];
  returningCustomerSparkline: number[];
  ordersFulfilledSparkline: number[];
  totalOrdersSparkline: number[];
}

export type TimeSeriesGranularity = "Auto" | "Hourly" | "Daily" | "Weekly" | "Monthly";

export interface TimeSeriesDataPointDto {
  date: string;
  value: number;
  comparisonValue: number | null;
}

/**
 * Result DTO for time series chart data including aggregated values.
 * All calculations are performed server-side to avoid frontend logic duplication.
 */
export interface TimeSeriesResultDto {
  dataPoints: TimeSeriesDataPointDto[];
  periodTotal: number;
  comparisonTotal: number | null;
  percentChange: number | null;
  granularity?: TimeSeriesGranularity;
}

export interface ReportFilterOptionDto {
  value: string;
  label: string;
}

export interface SalesBreakdownDto {
  grossSales: number;
  grossSalesChange: number;
  discounts: number;
  discountsChange: number;
  returns: number;
  returnsChange: number;
  netSales: number;
  netSalesChange: number;
  shippingCharges: number;
  shippingChargesChange: number;
  paymentFees?: number;
  paymentFeesChange?: number;
  returnFees: number;
  returnFeesChange: number;
  giftCardsSold?: number;
  giftCardsSoldChange?: number;
  taxes: number;
  taxesChange: number;
  totalSales: number;
  totalSalesChange: number;
  totalCost: number;
  totalCostChange: number;
  grossProfit: number;
  grossProfitChange: number;
  grossProfitMargin: number;
  grossProfitMarginChange: number;
  currencyCode?: string;
}

export interface BestSellerItemDto {
  productId: string | null;
  productRootId: string | null;
  sku: string;
  name: string;
  variantName: string | null;
  vendor: string | null;
  unitsSold: number;
  orderCount: number;
  grossRevenue: number;
  discounts: number;
  netRevenue: number;
  totalCost: number;
  grossProfit: number;
  grossMarginPercent: number;
}

export interface BestSellersReportDto {
  currencyCode: string;
  startDate: string;
  endDate: string;
  totalUnitsSold: number;
  totalNetRevenue: number;
  items: BestSellerItemDto[];
}

export interface TaxLiabilityRowDto {
  countryCode: string;
  countryName: string;
  regionCode: string;
  regionName: string;
  taxGroupId: string | null;
  taxGroupName: string;
  taxRate: number;
  taxStatus: string;
  isReverseCharge: boolean;
  isTaxExempt: boolean;
  invoiceCount: number;
  netSales: number;
  taxableSales: number;
  exemptSales: number;
  taxCollected: number;
  grossTotal: number;
}

export interface TaxLiabilityReportDto {
  currencyCode: string;
  startDate: string;
  endDate: string;
  totalNetSales: number;
  totalTaxableSales: number;
  totalExemptSales: number;
  totalReverseChargeSales: number;
  totalZeroRatedSales: number;
  totalTaxCollected: number;
  totalInvoiceCount: number;
  availableCountries: string[];
  availableCountryOptions?: ReportFilterOptionDto[];
  availableRegionOptions?: ReportFilterOptionDto[];
  availableTaxGroupOptions?: ReportFilterOptionDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
  items: TaxLiabilityRowDto[];
}

export type ProductPerformanceGroupBy = "Sku" | "Product" | "Collection" | "Vendor";

export interface ProductPerformanceRowDto {
  groupKey: string;
  label: string;
  secondaryLabel: string | null;
  productId: string | null;
  productRootId: string | null;
  collectionId: string | null;
  vendor: string | null;
  unitsSold: number;
  orderCount: number;
  grossRevenue: number;
  discounts: number;
  returnsAmount: number;
  netRevenue: number;
  totalCost: number;
  grossProfit: number;
  grossMarginPercent: number;
  unitsReturned: number;
  returnRatePercent: number;
}

export interface ProductPerformanceReportDto {
  currencyCode: string;
  startDate: string;
  endDate: string;
  groupBy: ProductPerformanceGroupBy;
  totalOrderCount?: number;
  totalUnitsSold: number;
  totalUnitsReturned: number;
  overallReturnRatePercent: number;
  totalGrossRevenue: number;
  totalDiscounts: number;
  totalReturnsAmount: number;
  totalNetRevenue: number;
  totalCost: number;
  totalGrossProfit: number;
  overallGrossMarginPercent: number;
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
  items: ProductPerformanceRowDto[];
}

export type SalesDimension =
  | "Channel"
  | "Store"
  | "Market"
  | "Country"
  | "Currency"
  | "PaymentProvider"
  | "DiscountCode"
  | "Vendor"
  | "UtmSource"
  | "UtmSourceMedium"
  | "UtmCampaign"
  | "Referrer";

export interface DimensionalSalesRowDto {
  dimensionKey: string;
  label: string;
  secondaryLabel: string | null;
  orderCount: number;
  unitsSold: number;
  grossSales: number;
  discounts: number;
  returns: number;
  netSales: number;
  shipping: number;
  taxes: number;
  totalSales: number;
  averageOrderValue: number;
  shareOfSalesPercent: number;
  nativeTotalSales: number | null;
  nativeCurrencyCode: string | null;
}

export interface DimensionalSalesReportDto {
  currencyCode: string;
  startDate: string;
  endDate: string;
  dimension: SalesDimension;
  totalOrders: number;
  totalUnitsSold: number;
  totalGrossSales: number;
  totalDiscounts: number;
  totalReturns: number;
  totalNetSales: number;
  totalShipping: number;
  totalTaxes: number;
  totalSales: number;
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
  items: DimensionalSalesRowDto[];
}

export interface PaymentReconciliationRowDto {
  paymentProviderAlias: string;
  currencyCode: string;
  settlementCurrencyCode: string | null;
  capturedCount: number;
  capturedAmount: number;
  capturedNativeAmount: number;
  authorizedPendingCount: number;
  authorizedPendingAmount: number;
  refundCount: number;
  refundedAmount: number;
  chargebackCount: number;
  chargedBackAmount: number;
  openDisputeCount: number;
  openDisputeAmount: number;
  netCollectedAmount: number;
  giftCardsRedeemedAmount?: number;
  settledPaymentCount: number;
  expectedStoreAmount: number;
  grossSettledAmount?: number;
  settledAmount: number;
  providerFeesAmount?: number;
  realizedFxVariance: number;
  averagePricingRate: number | null;
  averageSettlementRate: number | null;
}

export interface PaymentReconciliationReportDto {
  currencyCode: string;
  startDate: string;
  endDate: string;
  totalCaptured: number;
  totalAuthorizedPending: number;
  totalRefunded: number;
  totalChargedBack: number;
  totalOpenDisputes: number;
  totalNetCollected: number;
  totalGiftCardsRedeemed?: number;
  totalExpectedStoreAmount: number;
  totalGrossSettledAmount?: number;
  totalSettledAmount: number;
  totalProviderFeesAmount?: number;
  totalRealizedFxVariance: number;
  totalTransactions: number;
  settledTransactionCount: number;
  availableProviders?: ReportFilterOptionDto[];
  availableCurrencies?: ReportFilterOptionDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
  items: PaymentReconciliationRowDto[];
}

export type InventoryHealthFilter = "All" | "LowStock" | "OutOfStock" | "DeadStock" | "Healthy";

export interface InventoryReportWarehouseOptionDto {
  id: string;
  name: string;
  code: string | null;
}

export interface InventoryValuationRowDto {
  productId: string;
  productRootId: string;
  warehouseId: string;
  warehouseName: string;
  sku: string;
  productName: string;
  variantName: string | null;
  vendor: string | null;
  trackStock: boolean;
  onHand: number;
  reserved: number;
  available: number;
  effectiveReorderPoint: number;
  unitCost: number;
  unitPrice: number;
  inventoryCostValue: number;
  inventoryRetailValue: number;
  unitsSoldInPeriod: number;
  sellThroughRatePercent: number;
  lastSoldUtc: string | null;
  daysSinceLastSale: number | null;
  daysOfInventoryRemaining: number | null;
  healthStatus: string;
  isLowStock: boolean;
  isOutOfStock: boolean;
  isDeadStock: boolean;
}

export interface InventoryValuationReportDto {
  currencyCode: string;
  startDate: string;
  endDate: string;
  filter: InventoryHealthFilter;
  deadStockDays: number;
  lowStockThreshold: number;
  totalSkus: number;
  totalOnHandUnits: number;
  totalReservedUnits: number;
  totalAvailableUnits: number;
  totalBackorderedUnits?: number;
  totalInventoryCostValue: number;
  totalInventoryRetailValue: number;
  averageSellThroughRatePercent: number;
  lowStockCount: number;
  outOfStockCount: number;
  deadStockCount: number;
  deadStockCostValue: number;
  filteredTotalOnHandUnits?: number;
  filteredTotalReservedUnits?: number;
  filteredTotalAvailableUnits?: number;
  filteredTotalInventoryCostValue?: number;
  filteredTotalInventoryRetailValue?: number;
  filteredTotalUnitsSold?: number;
  filteredAverageSellThroughRatePercent?: number;
  warehouses: InventoryReportWarehouseOptionDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
  items: InventoryValuationRowDto[];
}

export interface CustomerCohortPeriodCellDto {
  monthOffset: number;
  activeCustomers: number;
  retentionRatePercent: number;
  revenue: number;
}

export interface CustomerCohortRowDto {
  cohortMonth: string;
  cohortSize: number;
  cohortTotalRevenue: number;
  averageCohortLtv: number;
  periods: CustomerCohortPeriodCellDto[];
}

export interface CustomerCohortReportDto {
  currencyCode: string;
  startDate: string;
  endDate: string;
  newCustomerCount: number;
  returningCustomerCount: number;
  newCustomerRevenue: number;
  returningCustomerRevenue: number;
  newCustomerOrderCount: number;
  returningCustomerOrderCount: number;
  newCustomerAverageOrderValue: number;
  returningCustomerAverageOrderValue: number;
  returningCustomerRatePercent: number;
  totalCustomersWithOrders: number;
  averageLtv: number;
  medianLtv: number;
  p75Ltv: number;
  p90Ltv: number;
  averageOrdersPerCustomer: number;
  repeatPurchaseRatePercent: number;
  maxMonthOffset: number;
  cohorts: CustomerCohortRowDto[];
}

export type ReportExportFormat = "csv" | "xlsx";

export type ReportExportType =
  | "SalesBreakdown"
  | "BestSellers"
  | "TaxLiability"
  | "ProductPerformance"
  | "SalesByDimension"
  | "PaymentReconciliation"
  | "InventoryValuation"
  | "CustomerCohorts";

export type AnalyticsReportTab =
  | "overview"
  | "tax"
  | "products"
  | "dimensions"
  | "payments"
  | "inventory"
  | "cohorts";

export interface DateRange {
  startDate: Date;
  endDate: Date;
}

export type DateRangePreset = "today" | "last7days" | "last30days" | "thisMonth" | "lastMonth" | "custom";

export type ComparePreset = "previous" | "previousYear" | "custom";

export interface CompareState {
  isEnabled: boolean;
  preset: ComparePreset;
  customStartDate?: Date;
  customEndDate?: Date;
}

export interface DateRangeChangeDetail {
  startDate: Date;
  endDate: Date;
  preset: DateRangePreset;
  compare: CompareState;
  granularity: TimeSeriesGranularity;
}

export interface ReportExportRequestDetail {
  format: ReportExportFormat;
  reportType?: ReportExportType;
}
