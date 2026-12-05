using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello email configurations (<c>merchello-emails</c>).
/// </summary>
public sealed class MerchelloEmailEntityAdapter : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Emails;

    public override string Name => "Merchello Email";

    public override string Icon => "icon-message";

    public override string FormatForLlm(AISerializedEntity entity)
        => MerchelloEntityFormatHelper.FormatEntity(entity, "Merchello Email");
}
