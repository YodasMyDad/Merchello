using Merchello.Core.Seo.Helpers;
using Merchello.Core.Seo.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Seo.Factories;

public class UrlRedirectFactory
{
    public UrlRedirect Create(
        Guid? storeId,
        string sourcePath,
        string targetPath,
        int statusCode = 301,
        string? culture = null,
        Guid? productRootId = null,
        bool isFromHistory = false,
        string? createdBy = null)
    {
        var (normalizedCulture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(culture);
        var nowUtc = DateTime.UtcNow;

        return new UrlRedirect
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId == Guid.Empty ? null : storeId,
            Culture = normalizedCulture,
            CultureKey = cultureKey,
            SourcePath = sourcePath,
            TargetPath = targetPath,
            StatusCode = statusCode,
            ProductRootId = productRootId == Guid.Empty ? null : productRootId,
            IsFromHistory = isFromHistory,
            CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? null : TruncateActor(createdBy),
            DateCreatedUtc = nowUtc,
            DateUpdatedUtc = nowUtc
        };
    }

    private static string TruncateActor(string actor)
    {
        var trimmed = actor.Trim();
        return trimmed.Length > 255 ? trimmed[..255] : trimmed;
    }
}
