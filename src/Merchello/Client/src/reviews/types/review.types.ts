import type { ProviderSettingsScopeDto } from "@shared/types/provider-settings-scope.types.js";

export type ReviewStatusValue = 0 | 1 | 2 | 3;

export const REVIEW_STATUS = {
  Pending: 0 as ReviewStatusValue,
  Approved: 1 as ReviewStatusValue,
  Rejected: 2 as ReviewStatusValue,
  Spam: 3 as ReviewStatusValue,
} as const;

export type ReviewSortOrderValue = "MostRecent" | "HighestRated" | "LowestRated" | "MostHelpful";

export type ReviewInvitationTriggerValue = "ShipmentCreated" | "OrderDelivered" | "OrderPaid";

export interface ReviewPhotoDto {
  id: string;
  url: string;
  altText?: string | null;
}

export interface ReviewAdminDto {
  id: string;
  storeId?: string | null;
  productRootId: string;
  productName: string;
  productUrl?: string | null;
  productId?: string | null;
  customerId?: string | null;
  invoiceId?: string | null;
  orderId?: string | null;
  authorName: string;
  authorEmail?: string | null;
  reviewerLocation?: string | null;
  variantSummary?: string | null;
  rating: number;
  title?: string | null;
  body: string;
  status: ReviewStatusValue;
  statusLabel: string;
  statusCssClass: string;
  isVerifiedBuyer: boolean;
  helpfulYesCount: number;
  helpfulNoCount: number;
  merchantReply?: string | null;
  merchantReplyDateUtc?: string | null;
  merchantReplyAuthorName?: string | null;
  photos: ReviewPhotoDto[];
  sourceProvider: string;
  externalReviewId?: string | null;
  dateReviewedUtc: string;
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
  isAnonymized: boolean;
}

export interface ReviewAdminPageDto {
  items: ReviewAdminDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface StoreReviewSummaryDto {
  averageRating: number;
  totalReviews: number;
  pendingCount: number;
  approvedCount: number;
  rejectedCount: number;
  spamCount: number;
  verifiedCount: number;
  verifiedPercent: number;
  photoReviewsCount: number;
  providerAlias: string;
  isNativeProvider: boolean;
}

export interface ReviewQueryParams {
  status?: ReviewStatusValue;
  productRootId?: string;
  rating?: number;
  verifiedOnly?: boolean;
  withPhotosOnly?: boolean;
  search?: string;
  sortBy?: ReviewSortOrderValue;
  page?: number;
  pageSize?: number;
}

export interface ReviewProviderSelectOption {
  value: string;
  label: string;
}

export interface ReviewProviderFieldDto {
  key: string;
  label: string;
  description?: string | null;
  fieldType: string;
  isRequired: boolean;
  isSensitive: boolean;
  defaultValue?: string | null;
  placeholder?: string | null;
  options?: ReviewProviderSelectOption[] | null;
}

export interface ReviewProviderDto extends ProviderSettingsScopeDto {
  alias: string;
  displayName: string;
  icon?: string | null;
  iconSvg?: string | null;
  description?: string | null;
  supportsNativeReviews: boolean;
  supportsProductReviews: boolean;
  supportsStoreReviews: boolean;
  supportsInvitations: boolean;
  supportsPhotoUploads: boolean;
  setupInstructions?: string | null;
  isActive: boolean;
  isConfigured: boolean;
  configuration?: Record<string, string> | null;
}

export interface TestReviewProviderResultDto {
  isSuccessful: boolean;
  errorMessage?: string | null;
  details: Record<string, string>;
}

export interface StoreConfigurationReviewsDto {
  enabled: boolean;
  autoApproveVerified: boolean;
  autoApproveUnverified: boolean;
  allowGuestReviews: boolean;
  requireVerifiedToReview: boolean;
  allowPhotoUploads: boolean;
  maxPhotosPerReview: number;
  maxPhotoSizeMb: number;
  enableReviewInvitations: boolean;
  invitationTrigger: number | ReviewInvitationTriggerValue;
  invitationDelayDays: number;
  sendReminderEmail: boolean;
  reminderDelayDays: number;
  requireMarketingConsent: boolean;
  defaultSort: number | ReviewSortOrderValue;
}
