using System.Reflection;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A gateway that waits too long for an answer sends the event again. "200" closes the event for good, so it is only
/// right when the event was handled.
/// </summary>
[Collection("Integration Tests")]
public class RepeatedWebhookTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private Invoice _invoice = null!;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        _invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatDuringTheFirstDelivery_IsToldToComeBack(bool isFirstFailing)
    {
        var eventId = $"evt_{Guid.NewGuid():N}";
        var payments = HeldPaymentService.Create(fixture.GetService<IPaymentService>());
        var first = SendAsync(eventId, (IPaymentService)(object)payments);
        await payments.IsReached.WaitAsync(TimeSpan.FromSeconds(30));

        var (status, retryAfter) = await SendAsync(eventId);
        status.ShouldBe(503);
        retryAfter.ShouldNotBeNullOrEmpty();

        payments.Continue(isFirstFailing ? new InvalidOperationException("The database is gone.") : null);
        if (isFirstFailing)
        {
            await Should.ThrowAsync<InvalidOperationException>(first);
        }
        else
        {
            (await first).Status.ShouldBe(200);
        }

        (await SendAsync(eventId)).Status.ShouldBe(200);
        await using var db = fixture.CreateDbContext();
        (await db.Payments.AsNoTracking().Where(p => p.InvoiceId == _invoice.Id).ToListAsync()).ShouldHaveSingleItem().Amount.ShouldBe(100m);
    }

    private async Task<(int Status, string? RetryAfter)> SendAsync(string eventId, IPaymentService? payments = null)
    {
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        gateway
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        gateway
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = eventId,
                TransactionId = "pi_1",
                InvoiceId = _invoice.Id,
                Amount = 100m,
                CurrencyCode = _invoice.CurrencyCode
            });
        var providers = new Mock<IPaymentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(gateway.Object, new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var controller = new PaymentWebhookController(
            providers.Object,
            payments ?? fixture.GetService<IPaymentService>(),
            fixture.GetService<IInvoiceService>(),
            new WebhookSecurityService(
                fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                fixture.GetService<IRateLimiter>(),
                NullLogger<WebhookSecurityService>.Instance),
            NullLogger<PaymentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var answer = await controller.HandleWebhook("stripe");
        fixture.DbContext.ChangeTracker.Clear();
        return (answer.ShouldBeAssignableTo<ObjectResult>()!.StatusCode ?? 200, context.Response.Headers.RetryAfter);
    }

    /// <summary>Holds the first call that the controller makes after it has marked the event as being processed.</summary>
    public class HeldPaymentService : DispatchProxy
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IPaymentService _inner = null!;

        public Task IsReached => _reached.Task;

        public static HeldPaymentService Create(IPaymentService inner)
        {
            var proxy = (HeldPaymentService)(object)Create<IPaymentService, HeldPaymentService>();
            proxy._inner = inner;
            return proxy;
        }

        public void Continue(Exception? error)
        {
            if (error == null)
            {
                _continue.SetResult();
            }
            else
            {
                _continue.SetException(error);
            }
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IPaymentService.GetPaymentByTransactionIdAsync)
                ? FindLaterAsync((Task<Payment?>)targetMethod.Invoke(_inner, args)!)
                : targetMethod.Invoke(_inner, args);

        private async Task<Payment?> FindLaterAsync(Task<Payment?> find)
        {
            var found = await find;
            _reached.TrySetResult();
            await _continue.Task;
            return found;
        }
    }
}
