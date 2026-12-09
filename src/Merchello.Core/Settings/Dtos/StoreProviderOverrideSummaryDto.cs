namespace Merchello.Core.Settings.Dtos;

public class StoreProviderOverrideSummaryDto
{
    public string ProviderType { get; set; } = string.Empty;
    public string ProviderKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool HasGlobalConfiguration { get; set; }
    public bool HasStoreOverride { get; set; }
    public Guid? GlobalConfigurationId { get; set; }
    public Guid? StoreOverrideConfigurationId { get; set; }
    public bool EffectiveIsEnabled { get; set; }
    public string? StoreWebhookPath { get; set; }
}
