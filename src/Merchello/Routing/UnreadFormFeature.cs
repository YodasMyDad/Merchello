using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Merchello.Routing;

/// <summary>
/// Stands in for the form of a request while Umbraco picks the endpoint, so that the body stays unread.
/// See <see cref="KeepFormUnreadPolicy"/>.
/// </summary>
internal sealed class UnreadFormFeature(IFormFeature? original) : IFormFeature
{
    /// <summary>What the request had before, or null when it creates its own on first use.</summary>
    internal IFormFeature? Original { get; } = original;

    public bool HasFormContentType => false;

    public IFormCollection? Form { get; set; }

    public IFormCollection ReadForm() => FormCollection.Empty;

    public Task<IFormCollection> ReadFormAsync(CancellationToken cancellationToken) => Task.FromResult<IFormCollection>(FormCollection.Empty);
}
