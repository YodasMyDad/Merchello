using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.TaxGroup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.Notifications;

/// <summary>
/// A payment skips the step for handlers when the site has none. A handler that is not seen could not stop a payment.
/// </summary>
public class NotificationHandlerLookupTests
{
    [Fact]
    public void WithoutAHandler_ThereIsNothingToWaitFor() =>
        HasHandlers(services => services.AddSingleton(Mock.Of<INotificationAsyncHandler<TaxGroupSavedNotification>>())).ShouldBeFalse();

    [Fact]
    public void AnAsyncHandler_IsSeen() =>
        HasHandlers(services => services.AddTransient(_ => Mock.Of<INotificationAsyncHandler<PaymentCreatingNotification>>())).ShouldBeTrue();

    [Fact]
    public void ASyncHandler_IsSeen() =>
        HasHandlers(services => services.AddScoped(_ => Mock.Of<INotificationHandler<PaymentCreatingNotification>>())).ShouldBeTrue();

    private static bool HasHandlers(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        register(services);
        using var provider = services.BuildServiceProvider();
        INotificationHandlerLookup publisher = new MerchelloNotificationPublisher(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<MerchelloNotificationPublisher>.Instance);
        return publisher.HasHandlers<PaymentCreatingNotification>();
    }
}
