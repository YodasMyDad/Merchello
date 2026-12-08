using Merchello.Core.Upgrade.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Upgrade;

public class UpgradeDetectionHelperTests
{
    [Fact]
    public void IsV1ToV2Upgrade_WhenEmptyAppliedMigrations_ReturnsFalse()
    {
        UpgradeDetectionHelper.IsV1ToV2Upgrade([]).ShouldBeFalse();
        UpgradeDetectionHelper.IsV1ToV2Upgrade(null).ShouldBeFalse();
    }

    [Theory]
    [InlineData("20260220140323_Initial")]
    [InlineData("20260220140327_Initial")]
    public void IsV1ToV2Upgrade_WhenOnlyV1InitialMigrationApplied_ReturnsTrue(string migrationId)
    {
        UpgradeDetectionHelper.IsV1ToV2Upgrade([migrationId]).ShouldBeTrue();
        UpgradeDetectionHelper.GetDetectedSourceVersionLabel([migrationId]).ShouldBe("v1.0.0");
    }

    [Fact]
    public void IsV1ToV2Upgrade_WhenV101MigrationsApplied_ReturnsTrue()
    {
        string[] migrations =
        [
            "20260220140323_Initial",
            "20260310073228_AddAutoDiscountConfigToProductFeed",
        ];

        UpgradeDetectionHelper.IsV1ToV2Upgrade(migrations).ShouldBeTrue();
        UpgradeDetectionHelper.GetDetectedSourceVersionLabel(migrations).ShouldBe("v1.0.x");
    }

    [Fact]
    public void IsV1ToV2Upgrade_WhenSqlServerV101MigrationsApplied_ReturnsTrue()
    {
        string[] migrations =
        [
            "20260220140327_Initial",
            "20260310073231_AddAutoDiscountConfigToProductFeed",
        ];

        UpgradeDetectionHelper.IsV1ToV2Upgrade(migrations).ShouldBeTrue();
    }

    [Fact]
    public void IsV1ToV2Upgrade_WhenV2MigrationAlreadyApplied_ReturnsFalse()
    {
        string[] migrations =
        [
            "20260220140323_Initial",
            "20260310073228_AddAutoDiscountConfigToProductFeed",
            "20261205092420_AuditSchemaHardening",
        ];

        UpgradeDetectionHelper.IsV1ToV2Upgrade(migrations).ShouldBeFalse();
    }

    [Fact]
    public void IsV1ToV2Upgrade_WhenOnlyNonMerchelloMigrationsPresent_ReturnsFalse()
    {
        string[] umbracoOnlyMigrations =
        [
            "20240101000000_UmbracoInitialCreate",
            "20250601000000_UmbracoLockTable",
        ];

        UpgradeDetectionHelper.IsV1ToV2Upgrade(umbracoOnlyMigrations).ShouldBeFalse();
    }
}
