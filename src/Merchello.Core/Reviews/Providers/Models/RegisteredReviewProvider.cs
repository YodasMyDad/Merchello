using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;

namespace Merchello.Core.Reviews.Providers.Models;

/// <summary>
/// Wraps a discovered <see cref="IReviewProvider"/> instance with its persisted setting and decrypted configuration.
/// </summary>
public sealed class RegisteredReviewProvider(
    IReviewProvider provider,
    ReviewProviderSetting? setting,
    ReviewProviderConfiguration? configuration = null)
{
    public IReviewProvider Provider { get; } = provider ?? throw new ArgumentNullException(nameof(provider));

    public ReviewProviderSetting? Setting { get; } = setting;

    public ReviewProviderConfiguration? Configuration { get; } = configuration;

    public ReviewProviderMetadata Metadata => Provider.Metadata;

    public bool IsActive => Setting?.IsEnabled ?? false;

    public bool IsConfigured => Setting != null && !string.IsNullOrWhiteSpace(Setting.SettingsJson);
}
