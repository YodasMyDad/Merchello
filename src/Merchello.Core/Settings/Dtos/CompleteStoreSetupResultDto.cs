namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Response payload returned after completing the store setup wizard.
/// </summary>
public class CompleteStoreSetupResultDto
{
    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;

    public StoreSettingsDto Settings { get; set; } = new();

    public Guid? DefaultWarehouseId { get; set; }

    public bool SampleDataInstalled { get; set; }

    public string? SampleDataWarning { get; set; }

    public bool StarterKitInstalled { get; set; }

    public string? StarterKitWarning { get; set; }

    public string? StorefrontUrl { get; set; }
}
