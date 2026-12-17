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
export interface CustomerListParams {
  search?: string;
  page?: number;
  pageSize?: number;
  includeAnonymized?: boolean;
  marketingStatus?: string;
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
