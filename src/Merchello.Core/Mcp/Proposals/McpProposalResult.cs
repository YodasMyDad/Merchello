using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Short ways to end a proposal step with an error.
/// </summary>
internal static class McpProposalResult
{
    public static CrudResult<McpStagedProposalData> Rejected(string message) => Failed<McpStagedProposalData>(message);

    public static CrudResult<object> NotApplied(string message) => Failed<object>(message);

    /// <summary>
    /// Passes on the errors of a service that did not do what the proposal asked.
    /// </summary>
    public static CrudResult<object> NotApplied<T>(CrudResult<T> source, string fallback)
    {
        var result = new CrudResult<object>();
        result.Messages.AddRange(source.Messages.Where(m => m.ResultMessageType == ResultMessageType.Error));
        if (result.Success)
        {
            result.AddErrorMessage(fallback);
        }

        return result;
    }

    public static CrudResult<object> Applied(object output) => new() { ResultObject = output };

    private static CrudResult<T> Failed<T>(string message)
    {
        var result = new CrudResult<T>();
        result.AddErrorMessage(message);
        return result;
    }
}
