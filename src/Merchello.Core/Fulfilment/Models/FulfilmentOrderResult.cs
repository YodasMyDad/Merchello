namespace Merchello.Core.Fulfilment.Models;

/// <summary>
/// Result of submitting an order to a fulfilment provider.
/// </summary>
public record FulfilmentOrderResult
{
    public bool Success { get; init; }
    public string? ProviderReference { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Set this on a failure only when it is certain that the provider does not have the order, for example because it
    /// refused the credentials. Leave it false after a timeout, a dropped connection or a server error: the order may have
    /// arrived. A store can change its account while orders that were refused wait to be sent again.
    /// </summary>
    public bool IsRefused { get; init; }

    /// <summary>
    /// Set this on a failure when the provider may have the order and you cannot find out, for example after a timeout.
    /// Merchello then does not send the order again until a person confirms that the provider does not have it.
    /// </summary>
    public bool IsOutcomeUnknown { get; init; }

    public Dictionary<string, object> ExtendedData { get; init; } = [];

    public static FulfilmentOrderResult Succeeded(string providerReference)
        => new() { Success = true, ProviderReference = providerReference };

    public static FulfilmentOrderResult Failed(string errorMessage, string? errorCode = null)
        => new() { Success = false, ErrorMessage = errorMessage, ErrorCode = errorCode };

    /// <summary>A failure after which it is certain that the provider does not have the order.</summary>
    public static FulfilmentOrderResult Refused(string errorMessage, string? errorCode = null)
        => new() { Success = false, ErrorMessage = errorMessage, ErrorCode = errorCode, IsRefused = true };

    /// <summary>A failure after which the provider may have the order.</summary>
    public static FulfilmentOrderResult Unclear(string errorMessage, string? errorCode = null)
        => new() { Success = false, ErrorMessage = errorMessage, ErrorCode = errorCode, IsOutcomeUnknown = true };
}
