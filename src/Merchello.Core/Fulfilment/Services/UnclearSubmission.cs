using System.Net.Sockets;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Decides whether an order may already be at the fulfilment provider, although no reference was saved. Such an order must
/// not be sent again before the provider or a person has checked it, because the provider could ship it twice.
/// </summary>
internal static class UnclearSubmission
{
    /// <summary>Set on an order that waits until somebody has asked the provider.</summary>
    internal const string ExtendedDataKey = "Fulfilment:SubmissionUnclear";

    /// <summary>
    /// An attempt was started and neither a reference nor an error was saved for it. Only an attempt sets the provider
    /// configuration on an order, so the status does not matter: staff may have changed it since.
    /// </summary>
    public static bool IsUnfinished(Order order) =>
        order.FulfilmentProviderConfigurationId.HasValue &&
        string.IsNullOrEmpty(order.FulfilmentProviderReference) &&
        string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage);

    /// <summary>Whether somebody has to confirm that the provider does not have the order before it is sent again.</summary>
    public static bool NeedsConfirmation(Order order) =>
        string.IsNullOrEmpty(order.FulfilmentProviderReference) &&
        order.ExtendedData.TryGetValue(ExtendedDataKey, out var recorded) &&
        recorded.UnwrapJsonElement() is true;

    /// <summary>Whether an earlier attempt may have reached the provider.</summary>
    public static bool MayHaveArrived(Order order) =>
        IsUnfinished(order) || NeedsConfirmation(order) || FulfilmentRefusal.HasUncertainAttempt(order);

    /// <summary>Whether the call failed before a connection existed, so that nothing can have been sent.</summary>
    public static bool NeverConnected(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError }:
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.TryAgain or SocketError.NoData }:
                    return true;
            }
        }

        return false;
    }

    public static string Describe(string providerName, string? error)
    {
        var message = $"It is not certain whether {providerName} received this order. Ask them before you send it again, or they could ship it twice.";
        return string.IsNullOrWhiteSpace(error) ? message : $"{message} The error was: {error}";
    }
}
