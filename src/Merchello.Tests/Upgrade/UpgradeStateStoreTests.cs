using Merchello.Core.Upgrade.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Upgrade;

public class UpgradeStateStoreTests
{
    private readonly Dictionary<string, string> _values = [];
    private readonly Mock<IKeyValueService> _keyValueService = new();
    private readonly Mock<ILogger<UpgradeStateStore>> _logger = new();
    private readonly UpgradeStateStore _store;
    private string? _brokenKey;

    public UpgradeStateStoreTests()
    {
        _keyValueService.Setup(x => x.GetValue(It.IsAny<string>())).Returns((string key) =>
        {
            ThrowIfBroken(key);
            return _values.GetValueOrDefault(key);
        });
        _keyValueService.Setup(x => x.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) =>
        {
            ThrowIfBroken(key);
            _values[key] = value;
        });
        _store = new UpgradeStateStore(_keyValueService.Object, _logger.Object);
    }

    [Fact]
    public void Pause_WhenTheFlagsCannotBeRead_IsOnWithAWarningAndEndsByItself()
    {
        _brokenKey = "*";

        _store.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeTrue();
        _logger.Verify(x => x.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((message, _) => string.Concat(message).Contains("Treating it as paused")),
            It.IsAny<TimeoutException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

        _brokenKey = null;
        _store.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeFalse();
    }

    [Theory]
    [InlineData(UpgradeStateStore.DetectedKey)]
    [InlineData(UpgradeStateStore.SourceMigrationsKey)]
    [InlineData(UpgradeStateStore.LegacyUnpaidInvoicesAcknowledgedKey)]
    public void RecordV1UpgradeDetected_WhenOneValueCannotBeSaved_TellsTheCallerAndIsCompleteAfterASecondTry(string brokenKey)
    {
        _brokenKey = brokenKey;
        Should.Throw<TimeoutException>(() => _store.RecordV1UpgradeDetected(["20260220140323_Initial"]));

        _brokenKey = null;
        _store.RecordV1UpgradeDetected(["20260220140323_Initial"]);

        var state = _store.GetState();
        state.IsV1UpgradeDetected.ShouldBeTrue();
        state.SourceMigrations.ShouldBe(["20260220140323_Initial"]);
        state.DetectedUtc.ShouldNotBeNull();
        _store.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndingThePause_WhenItCannotBeSaved_TellsTheCallerAndCanBeRepeated(bool completesUpgrade)
    {
        Action endPause = completesUpgrade ? _store.MarkUpgradeCompleted : _store.MarkLegacyUnpaidInvoicesAcknowledged;
        _store.RecordV1UpgradeDetected(["20260220140323_Initial"]);

        _brokenKey = completesUpgrade ? UpgradeStateStore.CompletedKey : UpgradeStateStore.LegacyUnpaidInvoicesAcknowledgedKey;
        Should.Throw<TimeoutException>(endPause);
        _brokenKey = null;
        _store.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeTrue();

        endPause();
        _store.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeFalse();
    }

    [Fact]
    public void RecordV1UpgradeDetected_WhenStaffAlreadyEndedThePause_DoesNotPauseAgain()
    {
        _store.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        _store.MarkLegacyUnpaidInvoicesAcknowledged();

        _store.RecordV1UpgradeDetected(["20260220140323_Initial"]);

        _store.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeFalse();
    }

    private void ThrowIfBroken(string key)
    {
        if (_brokenKey == "*" || _brokenKey == key)
        {
            throw new TimeoutException("umbracoKeyValue");
        }
    }
}
