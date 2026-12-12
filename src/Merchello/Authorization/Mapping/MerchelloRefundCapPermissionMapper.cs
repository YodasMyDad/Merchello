using Merchello.Authorization.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Umbraco.Cms.Api.Management.Mapping.Permissions;
using Umbraco.Cms.Api.Management.ViewModels.UserGroup.Permissions;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Infrastructure.Persistence.Dtos;
using Umbraco.Cms.Infrastructure.Persistence.Mappers;

namespace Merchello.Authorization.Mapping;

/// <summary>
/// Maps Merchello refund cap granular permissions between Umbraco's database table
/// (<c>umbracoUserGroup2GranularPermission</c>), <see cref="MerchelloRefundCapGranularPermission"/>,
/// and the Management API <see cref="MerchelloRefundCapPermissionPresentationModel"/>.
/// </summary>
public sealed class MerchelloRefundCapPermissionMapper(
    IMerchelloPermissionEvaluator permissionEvaluator)
    : IPermissionPresentationMapper, IPermissionMapper
{
    /// <inheritdoc />
    public string Context => MerchelloRefundCapGranularPermission.ContextType;

    /// <inheritdoc />
    public Type PresentationModelToHandle => typeof(MerchelloRefundCapPermissionPresentationModel);

    /// <inheritdoc />
    public IGranularPermission MapFromDto(UserGroup2GranularPermissionDto dto) =>
        new MerchelloRefundCapGranularPermission
        {
            Permission = dto.Permission
        };

    /// <inheritdoc />
    public IEnumerable<IPermissionPresentationModel> MapManyAsync(IEnumerable<IGranularPermission> granularPermissions)
    {
        var list = granularPermissions.ToList();
        if (list.Count == 0)
        {
            yield break;
        }

        // Collapse multiple entries on the same group using the standard resolver semantics.
        var cap = Core.Authorization.Services.MerchelloPermissionEvaluator.ResolveRefundCapFromGranularPermissions(list);
        foreach (var model in CreatePresentationModels(cap))
        {
            yield return model;
        }
    }

    /// <inheritdoc />
    public IEnumerable<IGranularPermission> MapToGranularPermissions(IPermissionPresentationModel permissionViewModel)
    {
        if (permissionViewModel is not MerchelloRefundCapPermissionPresentationModel model)
        {
            yield break;
        }

        var token = MerchelloRefundCapGranularPermission.FormatPermission(
            model.IsUnlimited,
            model.MaxRefundAmount,
            model.EnforcePerInvoiceCumulative,
            model.CurrencyCode);

        yield return new MerchelloRefundCapGranularPermission
        {
            Permission = token
        };
    }

    /// <inheritdoc />
    public IEnumerable<IPermissionPresentationModel> AggregatePresentationModels(
        IUser user,
        IEnumerable<IPermissionPresentationModel> models)
    {
        var effectiveCap = permissionEvaluator.GetEffectiveRefundCap(user);
        if (!effectiveCap.CanRefund)
        {
            yield break;
        }

        foreach (var model in CreatePresentationModels(effectiveCap))
        {
            yield return model;
        }
    }

    /// <summary>
    /// One presentation model per currency bucket (carrying its <see cref="EffectiveRefundCap.CurrencyCode"/>), so
    /// currency-qualified caps such as <c>cap:10000@JPY</c> and multi-currency groups survive a backoffice save unchanged.
    /// </summary>
    private static IEnumerable<MerchelloRefundCapPermissionPresentationModel> CreatePresentationModels(EffectiveRefundCap cap)
    {
        IReadOnlyList<EffectiveRefundCap> buckets = !cap.IsUnlimited && cap.GroupCaps is { Count: > 0 } groupCaps
            ? groupCaps
            : [cap];

        return buckets.Select(bucket => new MerchelloRefundCapPermissionPresentationModel
        {
            IsUnlimited = bucket.IsUnlimited,
            MaxRefundAmount = bucket.MaxRefundAmount,
            EnforcePerInvoiceCumulative = bucket.EnforcePerInvoiceCumulative,
            CurrencyCode = bucket.CurrencyCode,
            Verbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                MerchelloRefundCapGranularPermission.FormatPermission(
                    bucket.IsUnlimited,
                    bucket.MaxRefundAmount,
                    bucket.EnforcePerInvoiceCumulative,
                    bucket.CurrencyCode)
            }
        });
    }
}
