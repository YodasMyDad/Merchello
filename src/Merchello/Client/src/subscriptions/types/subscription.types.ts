export type SubscriptionStatus =
  | 10
  | 20
  | 30
  | 40
  | 50
  | 60
  | 70
  | "Trialing"
  | "Active"
  | "PastDue"
  | "Paused"
  | "Cancelled"
  | "Ended"
  | "Unpaid";

export type SubscriptionStatusName =
  | "Trialing"
  | "Active"
  | "PastDue"
  | "Paused"
  | "Cancelled"
  | "Ended"
  | "Unpaid";

export type BillingInterval = 1 | 7 | 30 | 365 | "Daily" | "Weekly" | "Monthly" | "Yearly";

export type SellingPlanDiscountType = 0 | 10 | 20 | 30 | "None" | "Percentage" | "FixedAmount" | "FixedPrice";

export function normalizeSellingPlanDiscountType(
  value: SellingPlanDiscountType | number | string | null | undefined,
): "None" | "Percentage" | "FixedAmount" | "FixedPrice" {
  if (typeof value === "number") {
    switch (value) {
      case 10:
        return "Percentage";
      case 20:
        return "FixedAmount";
      case 30:
        return "FixedPrice";
      default:
        return "None";
    }
  }
  const s = String(value ?? "").trim().toLowerCase();
  if (s === "10" || s === "percentage") return "Percentage";
  if (s === "20" || s === "fixedamount") return "FixedAmount";
  if (s === "30" || s === "fixedprice") return "FixedPrice";
  return "None";
}

/** The answer to a change that makes each renewal cost more. Nothing was changed yet. */
export interface SubscriptionRenewalPriceChangeDto {
  error: string;
  currentRenewalTotal: number;
  formattedCurrentRenewalTotal: string;
  newRenewalTotal: number;
  formattedNewRenewalTotal: string;
  currencyCode: string;
}

export interface SubscriptionAddressDto {
  name?: string | null;
  company?: string | null;
  addressOne?: string | null;
  addressTwo?: string | null;
  townCity?: string | null;
  countyState?: string | null;
  regionCode?: string | null;
  postalCode?: string | null;
  country?: string | null;
  countryCode?: string | null;
  email?: string | null;
  phone?: string | null;
}

export interface SellingPlanDto {
  id: string;
  sellingPlanGroupId: string;
  name: string;
  description?: string | null;
  billingInterval: BillingInterval;
  billingIntervalCount: number;
  pricingAdjustmentType: SellingPlanDiscountType;
  pricingAdjustmentValue: number;
  trialDays?: number | null;
  isZeroUpfrontTrial: boolean;
  /** Renewals never charge shipping. Off: a physical product's renewals charge shipping. */
  freeRenewalShipping?: boolean;
  stripePriceId?: string | null;
  payPalPlanId?: string | null;
  braintreePlanId?: string | null;
  isActive: boolean;
  sortOrder: number;
}

export interface SellingPlanGroupDto {
  id: string;
  storeId?: string | null;
  name: string;
  merchantCode?: string | null;
  description?: string | null;
  allowOneTimePurchase: boolean;
  isActive: boolean;
  sortOrder: number;
  assignedProductCount: number;
  sellingPlans: SellingPlanDto[];
  dateCreated: string;
  dateUpdated: string;
}

export interface CreateSellingPlanDto {
  name: string;
  description?: string | null;
  billingInterval: number;
  billingIntervalCount: number;
  pricingAdjustmentType: number;
  pricingAdjustmentValue: number;
  trialDays?: number | null;
  isZeroUpfrontTrial: boolean;
  /** Renewals never charge shipping. Off: a physical product's renewals charge shipping. */
  freeRenewalShipping?: boolean;
  stripePriceId?: string | null;
  payPalPlanId?: string | null;
  braintreePlanId?: string | null;
  isActive: boolean;
  sortOrder: number;
}

export interface UpdateSellingPlanDto extends CreateSellingPlanDto {
  id?: string | null;
}

export interface CreateSellingPlanGroupDto {
  name: string;
  merchantCode?: string | null;
  description?: string | null;
  allowOneTimePurchase: boolean;
  isActive: boolean;
  sortOrder: number;
  sellingPlans: CreateSellingPlanDto[];
}

export interface UpdateSellingPlanGroupDto {
  name: string;
  merchantCode?: string | null;
  description?: string | null;
  allowOneTimePurchase: boolean;
  isActive: boolean;
  sortOrder: number;
  sellingPlans: UpdateSellingPlanDto[];
}

export interface ProductSellingPlansDto {
  productRootId: string;
  allowOneTimePurchase: boolean;
  requiresSellingPlan: boolean;
  assignedGroupIds: string[];
  assignedGroups: SellingPlanGroupDto[];
  availableGroups: SellingPlanGroupDto[];
}

export interface ChangeProductSellingPlansDto {
  addSellingPlanGroupIds?: string[];
  removeSellingPlanGroupIds?: string[];
}

export function normalizeSubscriptionStatus(status: SubscriptionStatus | number | string | null | undefined): SubscriptionStatusName {
  if (typeof status === "number") {
    switch (status) {
      case 10:
        return "Trialing";
      case 20:
        return "Active";
      case 30:
        return "PastDue";
      case 40:
        return "Paused";
      case 50:
        return "Cancelled";
      case 60:
        return "Ended";
      case 70:
        return "Unpaid";
      default:
        return "Active";
    }
  }
  const s = String(status ?? "").trim();
  switch (s) {
    case "10":
    case "Trialing":
      return "Trialing";
    case "20":
    case "Active":
      return "Active";
    case "30":
    case "PastDue":
      return "PastDue";
    case "40":
    case "Paused":
      return "Paused";
    case "50":
    case "Cancelled":
      return "Cancelled";
    case "60":
    case "Ended":
      return "Ended";
    case "70":
    case "Unpaid":
      return "Unpaid";
    default:
      return "Active";
  }
}

export function normalizeBillingInterval(interval: BillingInterval | number | string | null | undefined): "Daily" | "Weekly" | "Monthly" | "Yearly" {
  if (typeof interval === "number") {
    switch (interval) {
      case 1:
        return "Daily";
      case 7:
        return "Weekly";
      case 365:
        return "Yearly";
      default:
        return "Monthly";
    }
  }
  const normalized = String(interval ?? "").trim().toLowerCase();
  if (normalized === "1" || normalized === "daily") return "Daily";
  if (normalized === "7" || normalized === "weekly") return "Weekly";
  if (normalized === "365" || normalized === "yearly") return "Yearly";
  return "Monthly";
}

export interface SubscriptionProviderCapabilitiesDto {
  supportsPause: boolean;
  supportsQuantityChange: boolean;
  supportsCustomerPortal: boolean;
  supportsTrialPeriods: boolean;
  supportsCancelAtPeriodEnd: boolean;
  supportsSkipNextBilling?: boolean;
  supportsPaymentMethodChange?: boolean;
}

export interface SubscriptionListItemDto {
  id: string;
  storeId?: string | null;
  customerId: string;
  customerEmail: string;
  customerName: string;
  productId: string;
  sellingPlanId?: string | null;
  sellingPlanName?: string | null;
  planName: string;
  paymentProviderAlias: string;
  providerSubscriptionId: string;
  savedPaymentMethodId?: string | null;
  savedPaymentMethodLabel?: string | null;
  status: SubscriptionStatus;
  statusLabel?: string;
  statusCssClass?: string;
  billingInterval: BillingInterval;
  billingIntervalCount: number;
  amount: number;
  currencyCode: string;
  amountInStoreCurrency?: number | null;
  quantity: number;
  hasTrial?: boolean;
  trialEndsAt?: string | null;
  skippedBillingCyclesCount?: number;
  nextDeliverySkippedUntilUtc?: string | null;
  cancelAtPeriodEnd: boolean;
  isPaused: boolean;
  isDigitalProduct?: boolean;
  shippingAddress?: SubscriptionAddressDto | null;
  estimatedShippingCost?: number | null;
  renewalTotal?: number;
  hasFreeRenewalShipping?: boolean;
  pendingRenewalTotal?: number | null;
  shippingServiceName?: string | null;
  paymentFailureCount?: number;
  approvalRedirectUrl?: string | null;
  capabilities?: SubscriptionProviderCapabilitiesDto | null;
  currentPeriodStart?: string | null;
  currentPeriodEnd?: string | null;
  nextBillingDate?: string | null;
  dateCreated: string;
}

export interface SubscriptionSetUpLineDto {
  lineItemId: string;
  name: string;
  quantity: number;
  statusLabel: string;
  statusCssClass: string;
  message?: string | null;
  lastAttemptUtc?: string | null;
  canSetUp: boolean;
  requiresProviderCheck: boolean;
}

/** The subscriptions of an order that were paid but not set up. */
export interface SubscriptionSetUpDto {
  invoiceId: string;
  lines: SubscriptionSetUpLineDto[];
}

export interface SubscriptionInvoiceDto {
  id: string;
  invoiceId: string;
  invoiceNumber?: string | null;
  total?: number | null;
  currencyCode?: string | null;
  periodStart: string;
  periodEnd: string;
  providerInvoiceId?: string | null;
  dateCreated: string;
}

export interface SubscriptionDetailDto extends SubscriptionListItemDto {
  productName?: string | null;
  productSku?: string | null;
  providerCustomerId?: string | null;
  providerPlanId?: string | null;
  savedPaymentMethodId?: string | null;
  cancelledAt?: string | null;
  endedAt?: string | null;
  cancellationReason?: string | null;
  pausedAt?: string | null;
  resumeAt?: string | null;
  lastPaymentFailedAtUtc?: string | null;
  lastPaymentFailureReason?: string | null;
  dateUpdated?: string;
  invoices: SubscriptionInvoiceDto[];
}

export interface SubscriptionPageDto {
  items: SubscriptionListItemDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface SubscriptionMetricsDto {
  activeCount: number;
  trialingCount: number;
  pastDueCount: number;
  pausedCount: number;
  cancelledCount: number;
  unpaidCount?: number;
  monthlyRecurringRevenueInStoreCurrency: number;
  annualRecurringRevenueInStoreCurrency?: number;
  storeCurrencyCode: string;
}

export interface SearchProviderConfigFieldDto {
  key: string;
  label: string;
  description?: string | null;
  fieldType: string;
  isRequired: boolean;
  isSensitive: boolean;
  defaultValue?: string | null;
}

export interface SearchProviderInfoDto {
  key: string;
  displayName: string;
  description: string;
  icon?: string | null;
  isActive: boolean;
  supportsFacets: boolean;
  supportsSuggestions: boolean;
  supportsIncrementalIndexing: boolean;
  configurationFields: SearchProviderConfigFieldDto[];
  configuration: Record<string, string | null>;
}

export interface SearchIndexStatsDto {
  providerKey: string;
  indexedDocumentCount: number;
  lastRebuiltUtc?: string | null;
  lastUpdatedUtc?: string | null;
  isHealthy: boolean;
  statusMessage?: string | null;
}

export interface ProductBundleComponentDto {
  id: string;
  bundleProductId: string;
  componentProductId: string;
  componentName: string;
  componentSku: string;
  componentPrice: number;
  componentCostOfGoods: number;
  quantity: number;
  isOptional: boolean;
  priceAdjustment: number;
  sortOrder: number;
}

export interface ProductBundleConfigDto {
  productId: string;
  isBundle: boolean;
  fulfilmentMode: 0 | 1 | "PrePacked" | "ExplodeComponents";
  computedComponentCogs: number;
  computedAvailableStock?: number | null;
  components: ProductBundleComponentDto[];
  /** Parts that the selected store does not list. Saving keeps them. */
  hiddenComponentCount?: number;
}
