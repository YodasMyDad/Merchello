using Merchello.Core.Seo.Models;

namespace Merchello.Core.Seo.Services.Parameters;

public class GetProductUrlHistoryParameters
{
    public Guid ProductRootId { get; init; }
    public ProductUrlChangeResolution? Resolution { get; init; }
}
