namespace Merchello.AI.Tools;

internal static class MerchelloAIToolResults
{
    internal static object Unauthorized(string? requiredPermission = null) => new
    {
        error = string.IsNullOrWhiteSpace(requiredPermission)
            ? "Unauthorized: access to the Merchello backoffice section is required to use this tool."
            : $"Unauthorized: Merchello permission '{requiredPermission}' is required to use this tool."
    };

    internal static object NotFound(string message) => new
    {
        error = message
    };

    internal static object InvalidArgument(string message) => new
    {
        error = message
    };
}
