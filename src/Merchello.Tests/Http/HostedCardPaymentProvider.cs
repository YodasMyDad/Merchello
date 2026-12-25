using System.Collections.Concurrent;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;

namespace Merchello.Tests.Http;

/// <summary>
/// A stand-in for a gateway whose card fields are on the page. It approves every charge and remembers it. Add this assembly
/// with <c>AssemblyManager.AddAssembly</c> first, so it is found.
/// </summary>
public class HostedCardPaymentProvider : PaymentProviderBase
{
    public const string Alias = "test-hosted-card";
    public const string Method = "cards";

    /// <summary>The amount of each charge, by invoice.</summary>
    public static ConcurrentQueue<(Guid InvoiceId, decimal Amount)> Charges { get; } = new();

    public override PaymentProviderMetadata Metadata => new() { Alias = Alias, DisplayName = "Test card" };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
        [new() { Alias = Method, DisplayName = "Card", IntegrationType = PaymentIntegrationType.HostedFields }];

    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(PaymentSessionResult.HostedFields(Alias, Method, "/adapter.js", "/sdk.js", sessionId: $"session-{Guid.NewGuid():N}"));

    public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default)
    {
        Charges.Enqueue((request.InvoiceId, request.Amount ?? 0m));
        return Task.FromResult(PaymentResult.Completed($"charge-{Guid.NewGuid():N}", request.Amount ?? 0m));
    }
}
