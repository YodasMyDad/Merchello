using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Core.Developer.Services;

/// <summary>
/// Holds a reference to the host <see cref="IServiceCollection"/> so
/// <see cref="NotificationDiscoveryService"/> can inspect registered notification handler descriptors
/// (including handlers registered by downstream composers) without instantiating handlers or opening DB scopes.
/// </summary>
public sealed class NotificationServiceDescriptors(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;
}
