export interface ReviewPhotoDto {
  id: string;
  url: string;
  altText?: string | null;
}

export interface ProductReviewDto {
  id: string;
  productRootId: string;
  productId?: string | null;
  authorName: string;
  reviewerLocation?: string | null;
  variantSummary?: string | null;
  rating: number;
  title?: string | null;
  body: string;
  isVerifiedBuyer: boolean;
  helpfulYesCount: number;
  helpfulNoCount: number;
  merchantReply?: string | null;
  merchantReplyDateUtc?: string | null;
  merchantReplyAuthorName?: string | null;
  photos: ReviewPhotoDto[];
  sourceProvider: string;
  dateReviewedUtc: string;
}

export type ReviewSortOrderValue = "MostRecent" | "HighestRated" | "LowestRated" | "MostHelpful";

export interface ProductReviewPageDto {
  items: ProductReviewDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
  sortBy?: ReviewSortOrderValue | number;
}

export interface ReviewSummaryDto {
  productRootId: string;
  averageRating: number;
  totalReviews: number;
  verifiedReviews: number;
  photoReviews: number;
  ratingCounts: Record<string, number>;
  providerAlias: string;
  enabled: boolean;
  allowsSubmissions: boolean;
  allowsPhotoUploads: boolean;
  maxPhotosPerReview: number;
  maxPhotoSizeMb: number;
  requireVerifiedToReview: boolean;
  allowGuestReviews: boolean;
}

export interface StoreReviewCarouselItemDto {
  id: string;
  productRootId: string;
  productName: string;
  productUrl?: string | null;
  productImageUrl?: string | null;
  authorName: string;
  reviewerLocation?: string | null;
  rating: number;
  title?: string | null;
  body: string;
  isVerifiedBuyer: boolean;
  photos: ReviewPhotoDto[];
  dateReviewedUtc: string;
}

export interface StoreReviewCarouselDto {
  averageRating: number;
  totalReviews: number;
  providerAlias: string;
  reviews: StoreReviewCarouselItemDto[];
}

export interface ReviewPhotoUploadResultDto {
  token: string;
  url: string;
  fileName: string;
  contentType: string;
  sizeBytes: number;
}

export interface ReviewVoteResultDto {
  reviewId: string;
  helpfulYesCount: number;
  helpfulNoCount: number;
  userVoteIsHelpful: boolean;
}
