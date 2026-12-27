namespace Merchello.Core.Checkout;

/// <summary>
/// Configuration settings for abandoned cart recovery feature.
/// </summary>
public class AbandonedCheckoutSettings
{
    /// <summary>
    /// Whether abandoned checkout tracking, detection, and scheduled recovery emails are enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When true, recovery emails are only sent if the customer explicitly opted into marketing at checkout.
    /// When false (default), recovery emails are sent unless the customer has opted out / unsubscribed.
    /// </summary>
    public bool RequireMarketingConsent { get; set; }

    /// <summary>
    /// Hours of inactivity before a checkout is considered abandoned.
    /// </summary>
    public double AbandonmentThresholdHours { get; set; } = 1.0;

    /// <summary>
    /// Days after which recovery tokens expire.
    /// </summary>
    public int RecoveryExpiryDays { get; set; } = 30;

    /// <summary>
    /// Interval in minutes between detection job runs.
    /// </summary>
    public int CheckIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// Base URL path for recovery links (customer-facing checkout page).
    /// </summary>
    public string RecoveryUrlBase { get; set; } = "/checkout/recover";

    /// <summary>
    /// Hours to wait after abandonment before sending first recovery email.
    /// </summary>
    public int FirstEmailDelayHours { get; set; } = 1;

    /// <summary>
    /// Hours to wait after first email before sending reminder email.
    /// </summary>
    public int ReminderEmailDelayHours { get; set; } = 24;

    /// <summary>
    /// Hours to wait after reminder email before sending final email.
    /// </summary>
    public int FinalEmailDelayHours { get; set; } = 48;

    /// <summary>
    /// Maximum number of recovery emails to send per abandoned checkout.
    /// </summary>
    public int MaxRecoveryEmails { get; set; } = 3;

    /// <summary>
    /// Days to keep expired or converted abandoned checkouts before hard-deleting them (0 = keep forever; default 90).
    /// </summary>
    public int FinishedRetentionDays { get; set; } = 90;
}
