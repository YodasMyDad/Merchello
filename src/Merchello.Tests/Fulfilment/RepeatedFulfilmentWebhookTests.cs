using Merchello.Controllers;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// A provider sends the same event again when it got no answer in time. Its event must not get lost, whatever happened to
/// the first delivery.
/// </summary>
[Collection("Integration Tests")]
public class RepeatedFulfilmentWebhookTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IFulfilmentProvider> _provider = new();
    private int _processed;

    public RepeatedFulfilmentWebhookTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "3pl",
            DisplayName = "3PL",
            SupportsWebhooks = true
        });
        _provider.Setup(p => p.ValidateWebhookAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatWhileTheFirstRuns_IsAskedToComeBack(bool doesTheFirstSucceed)
    {
        var configuration = await SeedAsync();
        int? repeat = null;
        SetUpProcessing(async () =>
        {
            if (_processed == 1)
            {
                repeat = await SendAsync(configuration);
            }

            return _processed > 1 || doesTheFirstSucceed;
        });

        (await SendAsync(configuration)).ShouldBe(doesTheFirstSucceed ? 200 : 500);
        repeat.ShouldBe(503);
        _processed.ShouldBe(1);

        (await SendAsync(configuration)).ShouldBe(200);
        _processed.ShouldBe(doesTheFirstSucceed ? 1 : 2);
        (await SendAsync(configuration)).ShouldBe(200);
        _processed.ShouldBe(doesTheFirstSucceed ? 1 : 2);
    }

    /// <summary>A failed delivery removes its record. Here it does so between the two questions that the repeat asks.</summary>
    [Fact]
    public async Task FirstDeliveryFailsWhileTheRepeatLooks_TheRepeatIsNotAnsweredAsDone()
    {
        var configuration = await SeedAsync();
        SetUpProcessing(() => Task.FromResult(true));
        (await Fulfilment.TryLogWebhookAsync(configuration.Id, "msg-1", eventType: null, payload: "{}")).ShouldBeTrue();
        var service = new Mock<IFulfilmentService>();
        service.Setup(s => s.TryLogWebhookAsync(configuration.Id, "msg-1", null, "{}", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var isLogged = await Fulfilment.TryLogWebhookAsync(configuration.Id, "msg-1", null, "{}");
                await _fixture.DbContext.FulfilmentWebhookLogs.ExecuteDeleteAsync();
                return isLogged;
            });
        service.Setup(s => s.IsWebhookInProgressAsync(configuration.Id, "msg-1", It.IsAny<CancellationToken>()))
            .Returns(() => Fulfilment.IsWebhookInProgressAsync(configuration.Id, "msg-1"));

        (await SendAsync(configuration, service.Object)).ShouldBe(503);

        _processed.ShouldBe(0);
        (await SendAsync(configuration)).ShouldBe(200);
        _processed.ShouldBe(1);
    }

    /// <summary>The site stopped in the middle, so nobody finished or removed the record.</summary>
    [Theory]
    [InlineData(5, 503, 0)]
    [InlineData(11, 200, 1)]
    public async Task FirstDeliveryWasCutOff_ALaterOneDoesTheWork(int minutesAgo, int answer, int processed)
    {
        var configuration = await SeedAsync();
        SetUpProcessing(() => Task.FromResult(true));
        (await Fulfilment.TryLogWebhookAsync(configuration.Id, "msg-1", eventType: null, payload: "{}")).ShouldBeTrue();
        var startedAt = DateTime.UtcNow.AddMinutes(-minutesAgo);
        await _fixture.DbContext.FulfilmentWebhookLogs.ExecuteUpdateAsync(s => s.SetProperty(x => x.ProcessedAt, startedAt));

        (await SendAsync(configuration)).ShouldBe(answer);

        _processed.ShouldBe(processed);
    }

    /// <summary>Earlier versions left the event type empty when the provider gave none. Those are done.</summary>
    [Fact]
    public async Task FinishedWebhookWithoutAnEventType_IsNotDoneAgain()
    {
        var configuration = await SeedAsync();
        SetUpProcessing(() => Task.FromResult(true));
        await Fulfilment.LogWebhookAsync(configuration.Id, "msg-1", eventType: null, payload: "{}");
        var longAgo = DateTime.UtcNow.AddHours(-1);
        await _fixture.DbContext.FulfilmentWebhookLogs.ExecuteUpdateAsync(s => s.SetProperty(x => x.ProcessedAt, longAgo));

        (await SendAsync(configuration)).ShouldBe(200);

        _processed.ShouldBe(0);
    }

    private void SetUpProcessing(Func<Task<bool>> process) => _provider
        .Setup(p => p.ProcessWebhookAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>()))
        .Returns(async () =>
        {
            _processed++;
            return new FulfilmentWebhookResult { Success = await process() };
        });

    private async Task<FulfilmentProviderConfiguration> SeedAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var configuration = data.CreateFulfilmentProviderConfiguration("3pl", "3PL");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return configuration;
    }

    private async Task<int?> SendAsync(FulfilmentProviderConfiguration configuration, IFulfilmentService? service = null)
    {
        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetProviderAsync("3pl", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(_provider.Object, configuration));
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream("{}"u8.ToArray());
        context.Request.Headers["webhook-id"] = "msg-1";
        var controller = new FulfilmentWebhookController(manager.Object, service ?? Fulfilment, NullLogger<FulfilmentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        return ((ObjectResult)await controller.HandleWebhook("3pl", CancellationToken.None)).StatusCode;
    }

    private IFulfilmentService Fulfilment => _fixture.GetService<IFulfilmentService>();
}
