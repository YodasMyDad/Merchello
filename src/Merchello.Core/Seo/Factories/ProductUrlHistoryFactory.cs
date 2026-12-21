using Merchello.Core.Seo.Helpers;
using Merchello.Core.Seo.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Seo.Factories;

public class ProductUrlHistoryFactory
{
    public ProductUrlHistory Create(
        Guid productRootId,
        string previousPath,
        string newPath,
        ProductUrlChangeKind changeKind,
        string? culture = null,
        Guid? productId = null,
        string? changedBy = null)
    {
        var (normalizedCulture, _) = UrlRedirectPathHelper.NormalizeCulture(culture);

        return new ProductUrlHistory
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductRootId = productRootId,
            ProductId = productId == Guid.Empty ? null : productId,
            Culture = normalizedCulture,
            PreviousPath = previousPath,
            NewPath = newPath,
            ChangeKind = changeKind,
            Resolution = ProductUrlChangeResolution.Pending,
            ChangedBy = string.IsNullOrWhiteSpace(changedBy) ? null : TruncateActor(changedBy),
            DateChangedUtc = DateTime.UtcNow
        };
    }

    private static string TruncateActor(string actor)
    {
        var trimmed = actor.Trim();
        return trimmed.Length > 255 ? trimmed[..255] : trimmed;
    }
}
