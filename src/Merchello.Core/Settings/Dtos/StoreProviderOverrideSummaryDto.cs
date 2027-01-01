namespace Merchello.Core.Settings.Dtos;

public class StoreProviderOverrideSummaryDto
{
    public string ProviderType { get; set; } = string.Empty;
    public string ProviderKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool HasGlobalConfiguration { get; set; }
    public bool HasStoreOverride { get; set; }

    /// <summary>
    /// Whether the store has settings of its own that it does not use, because the default store always uses the global ones.
    /// </summary>
    public bool IsStoreOverrideUnused { get; set; }
    public Guid? GlobalConfigurationId { get; set; }
    public Guid? StoreOverrideConfigurationId { get; set; }
    public bool EffectiveIsEnabled { get; set; }
    public string? StoreWebhookPath { get; set; }
}
