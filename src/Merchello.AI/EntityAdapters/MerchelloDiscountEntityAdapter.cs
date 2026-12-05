using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello discounts (<c>merchello-discounts</c>).
/// </summary>
public sealed class MerchelloDiscountEntityAdapter : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Discounts;

    public override string Name => "Merchello Discount";

    public override string Icon => "icon-tag";

    public override string FormatForLlm(AISerializedEntity entity)
        => MerchelloEntityFormatHelper.FormatEntity(entity, "Merchello Discount");
}
