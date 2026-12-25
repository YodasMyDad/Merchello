import type { OutstandingBalanceDto } from "@outstanding/types/outstanding.types.js";
import type { CustomerSegmentBadgeDto, SegmentLookupOptionDto } from "@customers/types/segment.types.js";

// Customer address DTO
export interface CustomerAddressDto {
  id: string;
  customerId: string;
  label: string | null;
  addressType: number;
  addressTypeLabel?: string | null;
  isDefault: boolean;
  name: string | null;
  company: string | null;
  addressOne: string | null;
  addressTwo: string | null;
  townCity: string | null;
  countyState: string | null;
  regionCode?: string | null;
  postalCode: string | null;
  country: string | null;
  countryCode: string | null;
  phone: string | null;
  dateCreated: string;
  dateUpdated: string;
}

export interface CreateCustomerAddressDto {
  label?: string | null;
  addressType: number;
  isDefault: boolean;
  name: string;
  company?: string | null;
  addressOne: string;
  addressTwo?: string | null;
  townCity: string;
  countyState?: string | null;
  regionCode?: string | null;
  postalCode: string;
  country: string;
  countryCode: string;
  phone?: string | null;
}

export interface UpdateCustomerAddressDto {
  label?: string | null;
  addressType?: number | null;
  isDefault?: boolean | null;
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
  phone?: string | null;
}

export enum MarketingOptInLevel {
  Unknown = 0,
  SingleOptIn = 10,
  ConfirmedOptIn = 20,
  PendingConfirmation = 30,
}

// Customer list item DTO
export interface CustomerListItemDto {
  id: string;
  email: string;
  firstName: string | null;
  lastName: string | null;
  phone: string | null;
  notes: string | null;
  taxExempt: boolean;
  taxExemptionNumber: string | null;
  preferredCulture?: string | null;
  memberKey: string | null;
  dateCreated: string;
  orderCount: number;
  totalSpend?: number;
  averageOrderValue?: number;
  currencyCode?: string | null;
  lastOrderDate?: string | null;
  countryCode?: string | null;
  country?: string | null;
  townCity?: string | null;
  tags: string[];
  isFlagged: boolean;
  acceptsMarketing: boolean;
  /** UTC timestamp when marketing consent was last explicitly updated */
  acceptsMarketingUpdatedAtUtc?: string | null;
  /** Source of the last marketing consent update */
  marketingConsentSource?: string | null;
  /** Opt-in confirmation level (Unknown, SingleOptIn, ConfirmedOptIn, PendingConfirmation) */
  marketingOptInLevel?: MarketingOptInLevel | number | string;
  /** Whether this customer can order on account with payment terms */
  hasAccountTerms: boolean;
  /** Payment terms in days (e.g., 30 for Net 30) */
  paymentTermsDays: number | null;
  /** Optional credit limit for the customer */
  creditLimit: number | null;
  /** True when GDPR erasure / PII anonymization has been executed */
  isAnonymized?: boolean;
  /** UTC timestamp when anonymization occurred */
  dateAnonymizedUtc?: string | null;
  /** UTC timestamp when the most recent account activation invitation email was sent */
  accountActivationInviteSentAtUtc?: string | null;
  /** UTC timestamp when the customer claimed and activated their member account */
  accountActivatedAtUtc?: string | null;
}

// Paginated response for customer list
export interface CustomerPageDto {
  items: CustomerListItemDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
}

// Query parameters for customer list
export type CustomerSortBy = "dateCreated" | "name" | "email" | "orders" | "totalSpend" | "lastOrderDate";
export type CustomerSortDir = "asc" | "desc";

export interface CustomerListParams {
  search?: string;
  page?: number;
  pageSize?: number;
  includeAnonymized?: boolean;
  marketingStatus?: string;
  tag?: string;
  isFlagged?: boolean;
  taxExempt?: boolean;
  hasAccountTerms?: boolean;
  hasMemberAccount?: boolean;
  countryCode?: string;
  segmentId?: string;
  sortBy?: CustomerSortBy;
  sortDir?: CustomerSortDir;
}

export interface CustomerMarketingConsentEventDto {
  id: string;
  dateCreated: string;
  actionDescription: string | null;
  previousAcceptsMarketing: boolean | null;
  newAcceptsMarketing: boolean | null;
  previousOptInLevel: string | null;
  newOptInLevel: string | null;
  consentSource: string | null;
  userName: string | null;
}

export interface CustomerSavedPaymentMethodDto {
  id: string;
  providerAlias: string;
  methodType: number | string;
  methodTypeLabel: string;
  cardBrand: string | null;
  last4: string | null;
  expiryMonth: number | null;
  expiryYear: number | null;
  displayLabel: string;
  billingName: string | null;
  billingEmail: string | null;
  isDefault: boolean;
  isVerified: boolean;
  dateCreated: string;
  dateLastUsed: string | null;
}

export interface CustomerGiftCardItemDto {
  id: string;
  maskedCode: string;
  cardType: number | string;
  cardTypeLabel: string;
  initialBalance: number;
  currentBalance: number;
  currencyCode: string;
  status: number | string;
  statusLabel: string;
  statusCssClass: string;
  isReloadable: boolean;
  expirationDate: string | null;
  dateCreated: string;
  relationship: string;
}

export interface CustomerSubscriptionSummaryDto {
  id: string;
  productId: string;
  planName: string;
  status: number | string;
  statusLabel: string;
  statusCssClass: string;
  amount: number;
  currencyCode: string;
  billingInterval: number | string;
  billingIntervalCount: number;
  quantity: number;
  nextBillingDate: string | null;
  currentPeriodEnd: string | null;
  isPaused: boolean;
  cancelAtPeriodEnd: boolean;
  paymentProviderAlias: string;
  dateCreated: string;
}

export interface CustomerAbandonedCheckoutSummaryDto {
  id: string;
  status: number | string;
  statusLabel: string;
  statusCssClass: string;
  basketTotal: number;
  currencyCode: string | null;
  currencySymbol: string | null;
  itemCount: number;
  recoveryEmailsSent: number;
  lastRecoveryEmailSentUtc: string | null;
  dateAbandoned: string | null;
  dateRecovered: string | null;
  dateConverted: string | null;
  lastActivityUtc: string;
  recoveredInvoiceId: string | null;
  isUnsubscribed: boolean;
}

export interface CustomerEmailDeliveryDto {
  id: string;
  topic: string;
  entityType: string | null;
  entityId: string | null;
  emailRecipients: string | null;
  emailSubject: string | null;
  status: number | string;
  statusLabel: string;
  statusCssClass: string;
  errorMessage: string | null;
  attemptNumber: number;
  dateCreated: string;
  dateSent: string | null;
  dateCompleted: string | null;
}

export interface CustomerDetailDto extends CustomerListItemDto {
  dateUpdated: string;
  anonymizedBy: string | null;
  firstOrderDate: string | null;
  cancelledOrderCount: number;
  totalStoreCreditBalance: number;
  totalGiftCardBalance: number;
  linkedMember: CustomerMemberAccountSummaryDto | null;
  outstandingBalance: OutstandingBalanceDto | null;
  segments: CustomerSegmentBadgeDto[];
  addresses: CustomerAddressDto[];
  marketingConsentHistory: CustomerMarketingConsentEventDto[];
  savedPaymentMethods: CustomerSavedPaymentMethodDto[];
  giftCards: CustomerGiftCardItemDto[];
  subscriptions: CustomerSubscriptionSummaryDto[];
  abandonedCheckouts: CustomerAbandonedCheckoutSummaryDto[];
  emailDeliveries: CustomerEmailDeliveryDto[];
}

export interface CustomerFilterOptionsDto {
  tags: string[];
  countries: SegmentLookupOptionDto[];
  segments: CustomerSegmentBadgeDto[];
}

export interface BulkCustomerTagsDto {
  customerIds: string[];
  addTags?: string[];
  removeTags?: string[];
}

export interface BulkCustomerSegmentDto {
  customerIds: string[];
  segmentId: string;
  action: "add" | "remove";
  notes?: string | null;
}

export interface BulkCustomerActionResultDto {
  totalRequested: number;
  succeededCount: number;
  skippedCount: number;
  failedCount: number;
  errors: string[];
}

export interface ExportCustomersRequestDto {
  customerIds?: string[];
  search?: string;
  includeAnonymized?: boolean;
  marketingStatus?: string;
  tag?: string;
  isFlagged?: boolean;
  taxExempt?: boolean;
  hasAccountTerms?: boolean;
  hasMemberAccount?: boolean;
  countryCode?: string;
  segmentId?: string;
  sortBy?: CustomerSortBy;
  sortDir?: CustomerSortDir;
}

// ============================================
// Migrated Customer Account Activation DTOs
// ============================================

export interface AccountActivationSummaryDto {
  unlinkedEligibleCount: number;
  invitedPendingCount: number;
  linkedMemberCount: number;
  hasEnabledEmailTemplate: boolean;
  hasStoreWebsiteUrl: boolean;
}

export interface SendAccountActivationInvitesDto {
  customerIds?: string[];
  segmentId?: string | null;
  onlyUninvited?: boolean;
  expiryDays?: number | null;
}

export interface AccountActivationInviteResultDto {
  totalRequested: number;
  eligibleCount: number;
  sentCount: number;
  skippedAlreadyLinkedCount: number;
  skippedAlreadyInvitedCount: number;
  skippedInvalidEmailCount: number;
  skippedOutOfScopeCount: number;
  failedCount: number;
  hasMoreEligible: boolean;
  hasEnabledEmailTemplate: boolean;
  emailTemplateWarning: string | null;
  errors: string[];
}

// Create customer DTO
export interface CreateCustomerDto {
  email: string;
  firstName?: string | null;
  lastName?: string | null;
  phone?: string | null;
  notes?: string | null;
  taxExempt?: boolean;
  taxExemptionNumber?: string | null;
  preferredCulture?: string | null;
  memberKey?: string | null;
  tags?: string[];
  isFlagged?: boolean;
  acceptsMarketing?: boolean;
  /** When true, explicitly cancels a pending double-opt-in marketing confirmation */
  cancelPendingMarketingConfirmation?: boolean;
  hasAccountTerms?: boolean;
  paymentTermsDays?: number | null;
  creditLimit?: number | null;
}

// Update customer DTO
export interface UpdateCustomerDto {
  email?: string | null;
  firstName?: string | null;
  lastName?: string | null;
  phone?: string | null;
  notes?: string | null;
  taxExempt?: boolean;
  taxExemptionNumber?: string | null;
  clearTaxExemptionNumber?: boolean;
  preferredCulture?: string | null;
  clearPreferredCulture?: boolean;
  memberKey?: string | null;
  clearMemberKey?: boolean;
  tags?: string[];
  isFlagged?: boolean;
  acceptsMarketing?: boolean;
  /** When true, explicitly cancels a pending double-opt-in marketing confirmation */
  cancelPendingMarketingConfirmation?: boolean;
  /** Whether this customer can order on account with payment terms */
  hasAccountTerms?: boolean;
  /** Payment terms in days (e.g., 30 for Net 30) */
  paymentTermsDays?: number | null;
  /** When true, clears the PaymentTermsDays */
  clearPaymentTermsDays?: boolean;
  /** Credit limit for the customer */
  creditLimit?: number | null;
  /** When true, clears the CreditLimit */
  clearCreditLimit?: boolean;
}

// ============================================
// Customer Privacy & GDPR DTOs
// ============================================

export interface CustomerMemberAccountSummaryDto {
  memberKey: string;
  username: string | null;
  email: string | null;
  name: string | null;
  isApproved: boolean;
  isLockedOut: boolean;
  createDate: string;
  lastLoginDate: string | null;
}

export interface CustomerPrivacySummaryDto {
  customerId: string;
  email: string;
  fullName: string | null;
  isAnonymized: boolean;
  dateAnonymizedUtc: string | null;
  anonymizedBy: string | null;
  invoiceCount: number;
  openOrderCount: number;
  openOrderInvoiceNumbers: string[];
  /** Invoices with a payment, capture or refund that the payment provider gave no clear answer about */
  unansweredPaymentInvoiceNumbers?: string[];
  addressCount: number;
  savedPaymentMethodCount: number;
  segmentMembershipCount: number;
  basketCount: number;
  abandonedCheckoutCount: number;
  downloadLinkCount: number;
  returnCount: number;
  subscriptionCount: number;
  activeSubscriptionCount: number;
  giftCardCount: number;
  activeBalanceGiftCardCount: number;
  discountUsageCount: number;
  outboundCommunicationCount: number;
  hasLinkedMember: boolean;
  linkedMemberKey: string | null;
  linkedMember: CustomerMemberAccountSummaryDto | null;
  canHardDelete: boolean;
  hardDeleteBlockers: string[];
  canErase: boolean;
  erasureBlockers: string[];
}

export interface EraseCustomerDto {
  reason: string;
  confirmationEmail?: string | null;
  deleteLinkedMember?: boolean;
  allowEraseWithOpenOrders?: boolean;
  scrubInvoiceStaffNotes?: boolean;
}

export interface ExternalProcessorChecklistItemDto {
  category: string;
  provider: string;
  externalReference: string;
  actionRequired: string;
}

/** Only sent when a customer was deleted and staff still have to do something. */
export interface CustomerDeleteResultDto {
  warnings: string[];
}

export interface CustomerErasureResultDto {
  customerId: string;
  anonymizedEmail: string;
  anonymizedAtUtc: string;
  anonymizedBy: string | null;
  invoicesPreservedAndScrubbed: number;
  ordersScrubbed: number;
  shipmentsScrubbed: number;
  paymentsScrubbed: number;
  addressesDeleted: number;
  segmentMembershipsDeleted: number;
  savedPaymentMethodsRevoked: number;
  savedPaymentMethodRevocationFailures: number;
  basketsDeleted: number;
  abandonedCheckoutsScrubbed: number;
  downloadLinksDeleted: number;
  outboundDeliveriesScrubbed: number;
  attachmentFoldersDeleted: number;
  returnsScrubbed: number;
  subscriptionsScrubbed: number;
  giftCardsScrubbed: number;
  eligibilityRulesUpdated: number;
  linkedMemberDeleted: boolean;
  externalProcessorChecklist: ExternalProcessorChecklistItemDto[];
  warnings: string[];
}

// ============================================
// Customer Merge DTOs & Strategies
// ============================================

export enum MergeMemberKeyStrategy {
  KeepTarget = 0,
  TakeSource = 1,
  Clear = 2,
}

export enum MergeMarketingStrategy {
  OptInIfEither = 0,
  KeepTarget = 1,
  TakeSource = 2,
}

export enum MergeAccountTermsStrategy {
  KeepTarget = 0,
  TakeSource = 1,
}

export enum MergeNotesStrategy {
  AppendSource = 0,
  KeepTarget = 1,
  TakeSource = 2,
}

export interface MergeCustomersPreviewRequestDto {
  sourceCustomerId: string;
  targetCustomerId: string;
}

export interface CustomerMergeConflictDto {
  field: string;
  description: string;
  sourceValue: string | null;
  targetValue: string | null;
  requiresExplicitResolution: boolean;
}

export interface CustomerMergeConflictResolutionDto {
  memberKeyStrategy?: MergeMemberKeyStrategy | null;
  marketingStrategy?: MergeMarketingStrategy;
  accountTermsStrategy?: MergeAccountTermsStrategy;
  notesStrategy?: MergeNotesStrategy;
  reSignDownloadLinks?: boolean;
}

export interface MergeCustomersDto {
  sourceCustomerId: string;
  targetCustomerId: string;
  resolution?: CustomerMergeConflictResolutionDto | null;
}

export interface CustomerMergePreviewDto {
  sourceCustomer: CustomerListItemDto;
  targetCustomer: CustomerListItemDto;
  invoicesToTransfer: number;
  addressesToTransfer: number;
  duplicateAddressesToSkip: number;
  savedPaymentMethodsToTransfer: number;
  duplicatePaymentMethodsToSkip: number;
  segmentMembershipsToTransfer: number;
  duplicateSegmentMembershipsToSkip: number;
  basketsToTransfer: number;
  abandonedCheckoutsToTransfer: number;
  downloadLinksToTransfer: number;
  downloadLinksToReSignCount: number;
  discountUsagesToTransfer: number;
  upsellEventsToTransfer: number;
  returnsToTransfer: number;
  subscriptionsToTransfer: number;
  giftCardsToTransfer: number;
  eligibilityRulesToUpdate: number;
  conflicts: CustomerMergeConflictDto[];
  warnings: string[];
  canMerge: boolean;
}

export interface CustomerMergeResultDto {
  sourceCustomerId: string;
  targetCustomerId: string;
  targetCustomer: CustomerListItemDto;
  invoicesTransferred: number;
  addressesTransferred: number;
  duplicateAddressesSkipped: number;
  savedPaymentMethodsTransferred: number;
  duplicatePaymentMethodsSkipped: number;
  segmentMembershipsTransferred: number;
  downloadLinksTransferred: number;
  reSignedDownloadLinkCount: number;
  discountUsagesTransferred: number;
  upsellEventsTransferred: number;
  returnsTransferred: number;
  subscriptionsTransferred: number;
  giftCardsTransferred: number;
  eligibilityRulesUpdated: number;
  mergedAtUtc: string;
  warnings: string[];
}
