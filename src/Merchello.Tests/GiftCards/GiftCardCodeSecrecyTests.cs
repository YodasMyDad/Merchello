using System.Collections.Concurrent;
using Merchello.Core;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Whoever reads a full code in a log or a message can spend the card.
/// </summary>
[Collection("Integration Tests")]
public class GiftCardCodeSecrecyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public GiftCardCodeSecrecyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData("1234-5678-9012-3456", "GC-1234567890123456", true)]
    [InlineData("gc 1234 5678 9012 3456", "GC-1234567890123456", true)]
    [InlineData("\uFF11\uFF12\uFF13\uFF14\uFF15\uFF16\uFF17\uFF18", "12345678", true)]
    [InlineData("12345678", "GIFT-12345678", true)]
    [InlineData("No. 1234-5678-9012", "GIFT-1234567890123456", true)]
    [InlineData("Card 9012 3456 7890 1234 (gift)", "SHOPCARD-9012345678901234", true)]
    [InlineData("GIFTCARD-0001", "GIFTCARD-ABCDEFGH23456789", false)]
    [InlineData("SN-0001", "GC-1234567890123456", false)]
    [InlineData("3456", "GC-1234567890123456", false)]
    [InlineData(null, "GC-1234567890123456", false)]
    public void PrintedNumberThatGivesTheCodeAway_IsTheSameSecret(string? printedNumber, string code, bool isSame) =>
        GiftCardCodeMask.IsSameSecret(printedNumber, code).ShouldBe(isSame);

    [Fact]
    public async Task CodeThatIsAlreadyUsed_IsNotInTheLogOrTheMessage()
    {
        const string code = "SECRET-CODE-1234";
        var log = new CollectingLogger();
        var service = CreateService(log, Mock.Of<IMerchelloNotificationPublisher>());
        (await service.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 5m, CustomCode = code })).Success.ShouldBeTrue();

        var second = await service.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 5m, CustomCode = code });

        second.Success.ShouldBeFalse();
        second.Messages.ShouldAllBe(m => !m.Message!.Contains(code));
        log.Lines.ShouldAllBe(line => !line.Contains(code));
    }

    /// <summary>
    /// Another server saved the same code after this one checked it.
    /// </summary>
    [Fact]
    public async Task DuplicateReportedByTheDatabase_IsLoggedWithoutTheCode()
    {
        const string code = "SECRET-CODE-5678";
        var log = new CollectingLogger();
        var duplicate = new Microsoft.EntityFrameworkCore.DbUpdateException(
            "An error occurred while saving the entity changes.",
            new InvalidOperationException($"SQLite Error 19: 'UNIQUE constraint failed: merchelloGiftCards.Code'. ({code})"));
        var scope = new Mock<IEFCoreScope<MerchelloDbContext>>();
        scope.Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<bool>>>())).ThrowsAsync(duplicate);
        var scopes = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopes.SetReturnsDefault(scope.Object);
        var service = CreateService(log, Mock.Of<IMerchelloNotificationPublisher>(), scopes.Object);

        var result = await service.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 5m, CustomCode = code });

        result.Success.ShouldBeFalse();
        log.Lines.ShouldNotBeEmpty();
        log.Lines.ShouldAllBe(line => !line.Contains(code));
    }

    [Fact]
    public async Task CodeThatDoesNotFit_IsRefusedBeforeTheDatabaseRepeatsIt()
    {
        var code = new string('X', 51);
        var log = new CollectingLogger();
        var service = CreateService(log, Mock.Of<IMerchelloNotificationPublisher>());

        var result = await service.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 5m, CustomCode = code });
        var bulk = await service.BulkGenerateAsync(new BulkGenerateGiftCardsParameters { Count = 1, InitialBalance = 5m, CodePrefix = code });

        result.Success.ShouldBeFalse();
        result.Messages.ShouldAllBe(m => !m.Message!.Contains(code));
        bulk.Success.ShouldBeFalse();
        log.Lines.ShouldAllBe(line => !line.Contains(code));
    }

    [Theory]
    [InlineData("GC-ABCDEFGH2345", "****-2345", "GC-****-2345")]
    [InlineData("ABCDEFGH", "****-EFGH", "****-EFGH")]
    [InlineData("GC-12345", "****", "GC-****")]
    [InlineData("1234", "****", "****")]
    [InlineData("", "****", "****")]
    public void Mask_NeverGivesMostOfACodeAway(string code, string masked, string withPrefix)
    {
        GiftCardCodeMask.Mask(code).ShouldBe(masked);
        CreateService(new CollectingLogger(), Mock.Of<IMerchelloNotificationPublisher>()).MaskCode(code).ShouldBe(withPrefix);
    }

    [Theory]
    [InlineData("____")]
    [InlineData("%%%%")]
    [InlineData("[A-Z]")]
    [InlineData("****-____")]
    [InlineData("GC-%")]
    public async Task Search_WildcardsAreText(string search)
    {
        var giftCards = _fixture.GetService<IGiftCardService>();
        (await giftCards.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 50m, CurrencyCode = "GBP" })).Success.ShouldBeTrue();

        (await giftCards.QueryGiftCardsAsync(new GiftCardQueryParameters { Search = search })).TotalItems.ShouldBe(0);
    }

    private GiftCardService CreateService(
        ILogger<GiftCardService> logger,
        IMerchelloNotificationPublisher publisher,
        IEFCoreScopeProvider<MerchelloDbContext>? scopes = null) =>
        new(
            scopes ?? _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<GiftCardFactory>(),
            _fixture.GetService<ICurrencyService>(),
            publisher,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            logger);

    private sealed class CollectingLogger : ILogger<GiftCardService>
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");
    }
}
