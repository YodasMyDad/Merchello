namespace Merchello.AI.Tools;

internal static class MerchelloAIToolResults
{
    internal static object Unauthorized() => new
    {
        error = "Unauthorized: access to the Merchello backoffice section is required to use this tool."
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
