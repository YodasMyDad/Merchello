namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Backoffice DTO for store-scoped Back-in-Stock Waitlist settings.
/// </summary>
public class StoreConfigurationBackInStockDto
{
    public bool Enabled { get; set; } = true;

    public int MinimumAvailableStock { get; set; } = 1;

    public int NotificationBatchSize { get; set; } = 100;

    public int MaxNotificationsPerRun { get; set; } = 500;

    public int ExpireAfterDays { get; set; } = 90;

    public int FinishedRetentionDays { get; set; } = 90;
}
