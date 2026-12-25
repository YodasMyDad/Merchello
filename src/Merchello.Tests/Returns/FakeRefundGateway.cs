using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Moq;

namespace Merchello.Tests.Returns;

/// <summary>
/// A gateway that keeps its own books: a refund is made once for each idempotency key, whatever it answers. Without
/// support for keys, every request that arrives pays again.
/// </summary>
internal sealed class FakeRefundGateway
{
    private readonly Dictionary<string, (Guid PaymentId, decimal Amount, string Reference)> _refunds = [];

    private readonly bool _supportsRefundIdempotency;

    private FakeRefundGateway(bool supportsRefundIdempotency) => _supportsRefundIdempotency = supportsRefundIdempotency;

    /// <summary>
    /// What the gateway does with the next requests. When it is empty, every refund succeeds.
    /// </summary>
    public Queue<FakeRefundAnswer> Answers { get; } = new();

    public List<RefundRequest> Requests { get; } = [];

    /// <summary>Runs after a refund was made, before the answer is given.</summary>
    public Action? OnRefund { get; set; }

    public int RefundCount => _refunds.Count;

    public decimal TotalRefunded => _refunds.Values.Sum(r => r.Amount);

    public decimal RefundedFor(Guid paymentId) => _refunds.Values.Where(r => r.PaymentId == paymentId).Sum(r => r.Amount);

    /// <summary>Everything that was paid for a key, with the repeats of a gateway that does not recognise it.</summary>
    public decimal PaidFor(string idempotencyKey) =>
        _refunds.Where(r => r.Key == idempotencyKey || r.Key.StartsWith($"{idempotencyKey} again")).Sum(r => r.Value.Amount);

    public string ReferenceOf(string idempotencyKey) => _refunds[idempotencyKey].Reference;

    public static FakeRefundGateway Register(ServiceTestFixture fixture, string alias, bool supportsPartialRefunds = true, bool supportsRefundIdempotency = true)
    {
        var gateway = new FakeRefundGateway(supportsRefundIdempotency);
        var provider = new Mock<IPaymentProvider>();
        provider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = alias,
            DisplayName = alias,
            SupportsRefunds = true,
            SupportsPartialRefunds = supportsPartialRefunds,
            SupportsRefundIdempotency = supportsRefundIdempotency
        });
        provider
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .Returns((RefundRequest request, CancellationToken token) => Task.FromResult(gateway.Refund(request, token)));
        fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, null));
        return gateway;
    }

    private RefundResult Refund(RefundRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        cancellationToken.ThrowIfCancellationRequested();
        var answer = Answers.TryDequeue(out var next) ? next : FakeRefundAnswer.Success;
        switch (answer)
        {
            case FakeRefundAnswer.LostBeforeRefund:
                throw new HttpRequestException("The connection was closed.");
            case FakeRefundAnswer.Refused:
                return RefundResult.Refused("The gateway refused this refund.");
            case FakeRefundAnswer.Failure:
                return RefundResult.Failure("The gateway answered with an error.");
        }

        var key = request.IdempotencyKey ?? Guid.NewGuid().ToString("N");
        if (!_supportsRefundIdempotency && _refunds.ContainsKey(key))
        {
            key = $"{key} again {_refunds.Count}";
        }

        if (!_refunds.TryGetValue(key, out var refund))
        {
            refund = (request.PaymentId, request.Amount!.Value, $"re_{Guid.NewGuid():N}");
            _refunds[key] = refund;
        }

        OnRefund?.Invoke();
        return answer == FakeRefundAnswer.LostAfterRefund
            ? throw new TaskCanceledException("The gateway did not answer in time.")
            : RefundResult.Successful(refund.Reference, refund.Amount);
    }
}
