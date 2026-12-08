export type SubscriptionStatus =
  | "Active"
  | "Trialing"
  | "PastDue"
  | "Paused"
  | "Cancelled"
  | "Ended";

export type BillingInterval = "Daily" | "Weekly" | "Monthly" | "Yearly";

export interface SubscriptionListItemDto {
  id: string;
  customerId: string;
  customerEmail: string;
  customerName: string;
  productId: string;
  planName: string;
  paymentProviderAlias: string;
  providerSubscriptionId: string;
  status: SubscriptionStatus;
  billingInterval: BillingInterval;
  billingIntervalCount: number;
  amount: number;
  currencyCode: string;
  quantity: number;
  cancelAtPeriodEnd: boolean;
  isPaused: boolean;
  currentPeriodStart?: string | null;
  currentPeriodEnd?: string | null;
  nextBillingDate?: string | null;
  dateCreated: string;
}

export interface SubscriptionInvoiceDto {
  id: string;
  subscriptionId: string;
  invoiceId: string;
  providerInvoiceId?: string | null;
  billingPeriodStart: string;
  billingPeriodEnd: string;
  amount: number;
  currencyCode: string;
  dateCreated: string;
}

export interface SubscriptionDetailDto extends SubscriptionListItemDto {
  storeId?: string | null;
  providerCustomerId?: string | null;
  providerPlanId?: string | null;
  savedPaymentMethodId?: string | null;
  hasTrial: boolean;
  trialEndsAt?: string | null;
  cancelledAt?: string | null;
  endedAt?: string | null;
  cancellationReason?: string | null;
  pausedAt?: string | null;
  resumeAt?: string | null;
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
  monthlyRecurringRevenueInStoreCurrency: number;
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
  fulfilmentMode: string;
  computedComponentCogs: number;
  computedAvailableStock?: number | null;
  components: ProductBundleComponentDto[];
}
