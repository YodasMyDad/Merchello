using System.Collections.Concurrent;
using System.Reflection;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// A shop can inherit from a built-in provider and override the older
/// <see cref="IPaymentProvider.CapturePaymentAsync(string, decimal?, string?, CancellationToken)"/>. The built-in one also
/// has <see cref="IPaymentCaptureProvider"/>, which would be used instead, so the shop's own capture is looked for here.
/// </summary>
internal static class OverriddenCapture
{
    private static readonly Type[] OldParameters = [typeof(string), typeof(decimal?), typeof(string), typeof(CancellationToken)];
    private static readonly Type[] NewParameters = [typeof(PaymentCaptureRequest), typeof(CancellationToken)];
    private static readonly ConcurrentDictionary<Type, bool> Known = new();

    /// <summary>
    /// Whether the class of this provider has its own older capture, on top of the one with a request. That one takes no
    /// idempotency key, so an unclear capture is never sent again before the gateway says that nothing was captured.
    /// </summary>
    internal static bool IsUsedBy(IPaymentProvider provider) => Known.GetOrAdd(provider.GetType(), type => IsUsedBy(type));

    internal static bool IsUsedBy(Type type) =>
        GetImplementer(type, typeof(IPaymentProvider), OldParameters) is { } older &&
        GetImplementer(type, typeof(IPaymentCaptureProvider), NewParameters) is { } newer &&
        older != newer &&
        newer.IsAssignableFrom(older);

    private static Type? GetImplementer(Type type, Type contract, Type[] parameters)
    {
        if (!contract.IsAssignableFrom(type))
        {
            return null;
        }

        var method = contract.GetMethod(nameof(IPaymentProvider.CapturePaymentAsync), BindingFlags.Public | BindingFlags.Instance, parameters);
        var map = type.GetInterfaceMap(contract);
        return map.TargetMethods[Array.IndexOf(map.InterfaceMethods, method)]?.DeclaringType;
    }
}
