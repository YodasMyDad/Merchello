namespace Merchello.Core.ApiKeys.Dtos;

public class CreateCommerceApiKeyResultDto
{
    public required CommerceApiKeyDto ApiKey { get; init; }

    /// <summary>
    /// Full raw API key (<c>mk_live_...</c>) returned ONCE on creation or rotation and never persisted.
    /// </summary>
    public required string PlaintextKey { get; init; }
}
