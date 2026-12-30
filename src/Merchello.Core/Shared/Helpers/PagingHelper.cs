namespace Merchello.Core.Shared.Helpers;

/// <summary>
/// Calculates where a page starts.
/// </summary>
internal static class PagingHelper
{
    /// <summary>
    /// The number of rows before a page. A page number can come from the address of a request, and
    /// <c>(page - 1) * pageSize</c> turns negative for a very large one. Such a page starts far behind the last row
    /// instead, at a number that search engines can still calculate <c>(skip + 1) * take</c> with.
    /// </summary>
    public static int GetSkip(int page, int pageSize)
    {
        var skip = (Math.Max(1, page) - 1L) * pageSize;
        return (int)Math.Min(skip, int.MaxValue / Math.Max(1, pageSize) - 1);
    }
}
