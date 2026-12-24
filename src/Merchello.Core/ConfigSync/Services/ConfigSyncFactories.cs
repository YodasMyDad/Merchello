using Merchello.Core.Accounting.Factories;
using Merchello.Core.Markets.Factories;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Settings.Factories;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>The factories that create what a config file adds.</summary>
internal sealed record ConfigSyncFactories(
    TaxGroupFactory TaxGroups,
    MerchelloStoreFactory Stores,
    MarketFactory Markets,
    CustomOrderStatusFactory OrderStatuses,
    DocumentTemplateFactory DocumentTemplates,
    ReturnFactory Returns);
