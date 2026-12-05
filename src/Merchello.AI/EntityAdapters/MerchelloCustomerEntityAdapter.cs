using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello customer segments (<c>merchello-customers</c>).
/// </summary>
public sealed class MerchelloCustomerEntityAdapter : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Customers;

    public override string Name => "Merchello Customer Segment";

    public override string Icon => "icon-users";

    public override string FormatForLlm(AISerializedEntity entity)
        => MerchelloEntityFormatHelper.FormatEntity(entity, "Merchello Customer Segment");
}
