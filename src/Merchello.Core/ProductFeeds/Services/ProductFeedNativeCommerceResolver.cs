using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedNativeCommerceResolver(ICommerceProtocolManager protocolManager)
    : IProductFeedPreloadableResolver, IProductFeedResolverMetadata
{
    private const string RunStateKey = "native-commerce:ucp-enabled";

    public string Alias => "native-commerce";
    public string Description => "Returns true when UCP protocol is enabled.";
    public string DisplayName => "Native Commerce (UCP)";
    public string? HelpText => "Automatically returns true when the UCP protocol adapter is enabled, enabling Google's Buy button on AI surfaces.";
    public bool SupportsArgs => false;
    public string? ArgsHelpText => null;
    public string? ArgsExampleJson => null;

    public async Task PreloadAsync(
        ProductFeedRunContext runContext,
        IReadOnlyCollection<IReadOnlyDictionary<string, string>> configuredArgSets,
        CancellationToken cancellationToken = default)
    {
        await protocolManager.GetAdaptersAsync(cancellationToken);
        var isEnabled = protocolManager.IsProtocolSupported(ProtocolAliases.Ucp);
        runContext.SetState(RunStateKey, isEnabled);
    }

    public async Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        if (context.RunContext != null &&
            context.RunContext.State.TryGetValue(RunStateKey, out var cached) &&
            cached is bool isCachedEnabled)
        {
            return isCachedEnabled ? "true" : null;
        }

        await protocolManager.GetAdaptersAsync(cancellationToken);
        var isEnabled = protocolManager.IsProtocolSupported(ProtocolAliases.Ucp);
        context.RunContext?.SetState(RunStateKey, isEnabled);
        return isEnabled ? "true" : null;
    }
}
