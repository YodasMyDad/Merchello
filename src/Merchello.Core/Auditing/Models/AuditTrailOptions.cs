namespace Merchello.Core.Auditing.Models;

/// <summary>
/// Configuration options for the compliance audit trail (<c>Merchello:AuditTrail</c>).
/// </summary>
public class AuditTrailOptions
{
    /// <summary>
    /// Enables or disables domain-wide audit trail logging. Defaults to <see langword="true"/>.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Retention period in days before <c>AuditTrailCleanupJob</c> purges aged records.
    /// Default: 2555 (~7 years, SOX/tax retention). Set to 0 or negative to disable automated purging.
    /// </summary>
    public int RetentionDays { get; set; } = 2555;

    /// <summary>
    /// Whether client IP addresses are stored on newly created audit entries.
    /// </summary>
    public bool IncludeIpAddress { get; set; } = true;

    /// <summary>
    /// Whether HTTP User-Agent headers are stored on newly created audit entries.
    /// </summary>
    public bool IncludeUserAgent { get; set; } = true;

    /// <summary>
    /// Field names (case-insensitive) whose old/new values are automatically redacted to <c>"[REDACTED]"</c>.
    /// </summary>
    public string[] SensitiveFields { get; set; } =
    [
        "Password",
        "CardNumber",
        "CVV",
        "SecurityCode",
        "Secret",
        "ApiKey",
        "KeyHash",
        "KeySalt",
        "PinHash",
        "PrivateKey",
        "AccessToken",
        "RefreshToken",
        "Token",
        "Nonce",
        "AuthHeader",
        "ConnectionString",
        "Credential"
    ];

    /// <summary>
    /// Actions excluded from logging by <c>IAuditTrailService</c>.
    /// </summary>
    public AuditAction[] ExcludedActions { get; set; } = [];

    /// <summary>
    /// Entity types (case-insensitive) excluded from logging by <c>IAuditTrailService</c>.
    /// </summary>
    public string[] ExcludedEntityTypes { get; set; } = [];
}
