using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// Store-scoped settings for product reviews, moderation, photo uploads, and post-purchase invitations.
/// </summary>
public class MerchelloStoreReviewsSettings
{
    public bool Enabled { get; set; } = true;

    public bool AutoApproveVerified { get; set; } = true;

    public bool AutoApproveUnverified { get; set; }

    public bool AllowGuestReviews { get; set; } = true;

    public bool RequireVerifiedToReview { get; set; }

    public bool AllowPhotoUploads { get; set; } = true;

    public int MaxPhotosPerReview { get; set; } = 4;

    public int MaxPhotoSizeMb { get; set; } = 5;

    public bool EnableReviewInvitations { get; set; }

    public ReviewInvitationTrigger InvitationTrigger { get; set; } = ReviewInvitationTrigger.ShipmentCreated;

    public int InvitationDelayDays { get; set; } = 7;

    public bool SendReminderEmail { get; set; } = true;

    public int ReminderDelayDays { get; set; } = 7;

    public bool RequireMarketingConsent { get; set; }

    public ReviewSortOrder DefaultSort { get; set; } = ReviewSortOrder.MostRecent;
}
