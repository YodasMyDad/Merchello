using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello upsell rules (<c>merchello-upsells</c>).
/// </summary>
public sealed class MerchelloUpsellEntityAdapter : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Upsells;

    public override string Name => "Merchello Upsell";

    public override string Icon => "icon-chart-curve";

    public override string FormatForLlm(AISerializedEntity entity)
        => MerchelloEntityFormatHelper.FormatEntity(entity, "Merchello Upsell");
}
