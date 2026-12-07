using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Xunit;

namespace Merchello.Tests.Security;

public class MerchelloPermissionEvaluatorTests
{
    private static MerchelloPermissionEvaluator CreateEvaluator(MerchelloAuthorizationOptions? options = null)
    {
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(options ?? new MerchelloAuthorizationOptions());
        return new MerchelloPermissionEvaluator(monitor.Object);
    }

    private static IReadOnlyUserGroup CreateGroup(
        string alias,
        IEnumerable<string>? permissions = null,
        IEnumerable<IGranularPermission>? granularPermissions = null)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns(alias);
        group.SetupGet(g => g.Permissions).Returns(
            permissions != null ? new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase) : new HashSet<string>());
        group.SetupGet(g => g.GranularPermissions).Returns(
            granularPermissions != null ? new HashSet<IGranularPermission>(granularPermissions) : new HashSet<IGranularPermission>());
        return group.Object;
    }

    private static IUser CreateUser(
        IEnumerable<string> allowedSections,
        params IReadOnlyUserGroup[] groups)
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("tester");
        user.SetupGet(u => u.AllowedSections).Returns(allowedSections.ToList());
        user.SetupGet(u => u.Groups).Returns(groups);
        return user.Object;
    }

    [Fact]
    public void All18Permissions_AreRegisteredWithMerchelloPrefix()
    {
        MerchelloPermissions.All.Count.ShouldBe(18);
        MerchelloPermissions.All.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(18);
        MerchelloPermissions.All.ShouldAllBe(p => MerchelloPermissions.IsMerchelloPermission(p));
    }

    [Fact]
    public void HasPermission_Denies_WhenUserLacksMerchelloSection()
    {
        var evaluator = CreateEvaluator();
        var adminGroup = CreateGroup(Umbraco.Cms.Core.Constants.Security.AdminGroupAlias, MerchelloPermissions.All);
        var user = CreateUser(["content", "media"], adminGroup);

        evaluator.HasSectionAccess(user).ShouldBeFalse();
        evaluator.HasPermission(user, MerchelloPermissions.Orders.Read).ShouldBeFalse();
        evaluator.GetEffectivePermissions(user).ShouldBeEmpty();
        evaluator.GetEffectiveRefundCap(user).CanRefund.ShouldBeFalse();
    }

    [Fact]
    public void HasPermission_BypassesForAdministrators_WhenEnabled()
    {
        var evaluator = CreateEvaluator(new MerchelloAuthorizationOptions
        {
            AdministratorsBypassGranularPermissions = true
        });
        var adminGroup = CreateGroup(Umbraco.Cms.Core.Constants.Security.AdminGroupAlias, permissions: []);
        var user = CreateUser([Constants.Sections.Merchello], adminGroup);

        evaluator.IsAdministrator(user).ShouldBeTrue();
        evaluator.HasPermission(user, MerchelloPermissions.Settings.Write).ShouldBeTrue();
        evaluator.HasPermission(user, MerchelloPermissions.Customers.Erase).ShouldBeTrue();
        evaluator.GetEffectivePermissions(user).Count.ShouldBe(18);
        evaluator.GetEffectiveRefundCap(user).IsUnlimited.ShouldBeTrue();
    }

    [Fact]
    public void HasPermission_UnionsPermissionsAcrossMultipleGroups()
    {
        var evaluator = CreateEvaluator();
        var ordersGroup = CreateGroup("orders", [MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write]);
        var customersGroup = CreateGroup("customers", [MerchelloPermissions.Customers.Read]);
        var user = CreateUser([Constants.Sections.Merchello], ordersGroup, customersGroup);

        evaluator.HasPermission(user, MerchelloPermissions.Orders.Read).ShouldBeTrue();
        evaluator.HasPermission(user, MerchelloPermissions.Customers.Read).ShouldBeTrue();
        evaluator.HasPermission(user, MerchelloPermissions.Payments.Refund).ShouldBeFalse();
        evaluator.HasAllPermissions(user, [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read]).ShouldBeTrue();
        evaluator.HasAllPermissions(user, [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Erase]).ShouldBeFalse();
        evaluator.HasAnyPermission(user, [MerchelloPermissions.Settings.Write, MerchelloPermissions.Orders.Write]).ShouldBeTrue();
    }

    [Fact]
    public void RefundCapAggregation_PicksHighestCapAndUnlimitedWinsAcrossGroups()
    {
        var evaluator = CreateEvaluator();

        var tier1 = CreateGroup(
            "support-tier1",
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:50|invoice" }]);
        var tier2 = CreateGroup(
            "support-tier2",
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:250" }]);
        var manager = CreateGroup(
            "finance-manager",
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "unlimited" }]);
        var noRefundGroup = CreateGroup(
            "catalog-only",
            [MerchelloPermissions.Catalog.Read],
            [new MerchelloRefundCapGranularPermission { Permission = "unlimited" }]);

        // Multi-group capped user: highest cap (250) wins with its per-invoice flag (false)
        var tieredUser = CreateUser([Constants.Sections.Merchello], tier1, tier2);
        var tieredCap = evaluator.GetEffectiveRefundCap(tieredUser);
        tieredCap.CanRefund.ShouldBeTrue();
        tieredCap.IsUnlimited.ShouldBeFalse();
        tieredCap.MaxRefundAmount.ShouldBe(250m);
        tieredCap.EnforcePerInvoiceCumulative.ShouldBeFalse();

        // Multi-group with one unlimited group: unlimited wins
        var managerUser = CreateUser([Constants.Sections.Merchello], tier1, manager);
        var managerCap = evaluator.GetEffectiveRefundCap(managerUser);
        managerCap.CanRefund.ShouldBeTrue();
        managerCap.IsUnlimited.ShouldBeTrue();
        managerCap.MaxRefundAmount.ShouldBeNull();

        // Granular refund cap without Payments.Refund verb does NOT grant refund access
        var catalogUser = CreateUser([Constants.Sections.Merchello], noRefundGroup);
        evaluator.GetEffectiveRefundCap(catalogUser).CanRefund.ShouldBeFalse();
    }

    [Fact]
    public void RefundCap_DefaultsToUnlimited_WhenGroupHasRefundVerbAndNoCapRow()
    {
        var evaluator = CreateEvaluator();
        var legacyGroup = CreateGroup("legacy-editors", [MerchelloPermissions.Payments.Refund], []);
        var user = CreateUser([Constants.Sections.Merchello], legacyGroup);

        var cap = evaluator.GetEffectiveRefundCap(user);
        cap.CanRefund.ShouldBeTrue();
        cap.IsUnlimited.ShouldBeTrue();
    }

    [Fact]
    public void EnforcementModes_AuditOnlyAndLegacySectionOnly_BehaveAsConfigured()
    {
        var restrictedGroup = CreateGroup("viewer", [MerchelloPermissions.Orders.Read]);
        var user = CreateUser([Constants.Sections.Merchello], restrictedGroup);

        var auditEvaluator = CreateEvaluator(new MerchelloAuthorizationOptions
        {
            EnforcementMode = MerchelloAuthorizationEnforcementMode.AuditOnly
        });
        auditEvaluator.HasPermission(user, MerchelloPermissions.Settings.Write).ShouldBeTrue();
        auditEvaluator.HasExplicitPermission(user, MerchelloPermissions.Settings.Write).ShouldBeFalse();

        var legacyEvaluator = CreateEvaluator(new MerchelloAuthorizationOptions
        {
            EnforcementMode = MerchelloAuthorizationEnforcementMode.LegacySectionOnly
        });
        legacyEvaluator.HasPermission(user, MerchelloPermissions.Settings.Write).ShouldBeTrue();
        legacyEvaluator.HasExplicitPermission(user, MerchelloPermissions.Settings.Write).ShouldBeTrue();
    }
}
