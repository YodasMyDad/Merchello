namespace Merchello.Core.Seo.Models;

/// <summary>
/// Review resolution state for a recorded <see cref="ProductUrlHistory"/> slug change.
/// Merchello never creates automatic 301 redirects silently; merchants explicitly choose
/// whether to activate a redirect or dismiss the flag.
/// </summary>
public enum ProductUrlChangeResolution
{
    Pending = 0,
    RedirectActive = 10,
    Dismissed = 20
}
