using System.Globalization;
using Merchello.Authorization.Mapping;
using Merchello.Authorization.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Infrastructure.Persistence.Dtos;
using Xunit;

namespace Merchello.Tests.Security;

public class MerchelloRefundCapPermissionMapperTests
{
    private static MerchelloRefundCapPermissionMapper CreateMapper()
    {
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        return new MerchelloRefundCapPermissionMapper(new MerchelloPermissionEvaluator(monitor.Object));
    }

    [Theory]
    [InlineData("unlimited", true, null, false)]
    [InlineData("cap:100", false, "100.0", false)]
    [InlineData("cap:250.5|invoice", false, "250.5", true)]
    [InlineData("cap:0|invoice", false, "0.0", true)]
    public void TryParseAndFormatPermission_RoundTripsAccurately(
        string token,
        bool expectedUnlimited,
        string? expectedAmountText,
        bool expectedCumulative)
    {
        var parsed = MerchelloRefundCapGranularPermission.TryParsePermission(
            token,
            out var isUnlimited,
            out var maxAmount,
            out var cumulative);

        parsed.ShouldBeTrue();
        isUnlimited.ShouldBe(expectedUnlimited);
        maxAmount.ShouldBe(expectedAmountText is not null ? decimal.Parse(expectedAmountText, CultureInfo.InvariantCulture) : null);
        cumulative.ShouldBe(expectedCumulative);

        var formatted = MerchelloRefundCapGranularPermission.FormatPermission(isUnlimited, maxAmount, cumulative);
        MerchelloRefundCapGranularPermission.TryParsePermission(
            formatted,
            out var roundTripUnlimited,
            out var roundTripAmount,
            out var roundTripCumulative).ShouldBeTrue();
        roundTripUnlimited.ShouldBe(expectedUnlimited);
        roundTripAmount.ShouldBe(maxAmount);
        roundTripCumulative.ShouldBe(expectedCumulative);
    }

    [Fact]
    public void Mapper_RoundTripsDtoToPresentationModelAndBack()
    {
        var mapper = CreateMapper();
        var dto = new UserGroup2GranularPermissionDto
        {
            Context = MerchelloRefundCapGranularPermission.ContextType,
            Permission = "cap:150.25|invoice"
        };

        var granular = mapper.MapFromDto(dto);
        granular.Context.ShouldBe(MerchelloRefundCapGranularPermission.ContextType);
        granular.Permission.ShouldBe("cap:150.25|invoice");

        var presentation = mapper.MapManyAsync([granular]).Single() as MerchelloRefundCapPermissionPresentationModel;
        presentation.ShouldNotBeNull();
        presentation.IsUnlimited.ShouldBeFalse();
        presentation.MaxRefundAmount.ShouldBe(150.25m);
        presentation.EnforcePerInvoiceCumulative.ShouldBeTrue();
        presentation.Verbs.ShouldContain("cap:150.25|invoice");

        var mappedBack = mapper.MapToGranularPermissions(presentation).Single();
        mappedBack.Context.ShouldBe(MerchelloRefundCapGranularPermission.ContextType);
        mappedBack.Permission.ShouldBe("cap:150.25|invoice");
    }
}
