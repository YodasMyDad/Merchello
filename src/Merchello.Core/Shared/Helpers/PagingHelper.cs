namespace Merchello.Core.Shared.Helpers;

/// <summary>
/// Calculates where a page starts.
/// </summary>
internal static class PagingHelper
{
    /// <summary>
    /// The number of rows before a page. A page number can come from the address of a request, and
    /// <c>(page - 1) * pageSize</c> turns negative for a very large one. Such a page starts far behind the last row
    /// instead.
    /// </summary>
    public static int GetSkip(int page, int pageSize) =>
        (int)Math.Min((Math.Max(1, page) - 1L) * pageSize, int.MaxValue);

    /// <summary>
    /// The same for a search engine, which still has to be able to calculate <c>(skip + 1) * take</c>.
    /// </summary>
    public static int GetSearchSkip(int page, int pageSize) =>
        Math.Min(GetSkip(page, pageSize), int.MaxValue / Math.Max(1, pageSize) - 1);
}
