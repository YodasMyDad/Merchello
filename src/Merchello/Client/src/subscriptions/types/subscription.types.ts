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
}

export interface SubscriptionListItemDto {
  id: string;
  storeId?: string | null;
  customerId: string;
  customerEmail: string;
  customerName: string;
  productId: string;
  planName: string;
  paymentProviderAlias: string;
  providerSubscriptionId: string;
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
  cancelAtPeriodEnd: boolean;
  isPaused: boolean;
  isDigitalProduct?: boolean;
  paymentFailureCount?: number;
  approvalRedirectUrl?: string | null;
  capabilities?: SubscriptionProviderCapabilitiesDto | null;
  currentPeriodStart?: string | null;
  currentPeriodEnd?: string | null;
  nextBillingDate?: string | null;
  dateCreated: string;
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
}
