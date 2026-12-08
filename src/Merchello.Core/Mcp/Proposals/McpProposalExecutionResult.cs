using Merchello.Core.Mcp.Dtos;

namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalExecutionResult
{
    public bool Succeeded { get; init; }

    public int StatusCode { get; init; } = 200;

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public McpProposalDetailDto? Proposal { get; init; }

    public object? ExecutionOutput { get; init; }

    public static McpProposalExecutionResult Ok(McpProposalDetailDto proposal, object? output = null) => new()
    {
        Succeeded = true,
        StatusCode = 200,
        Proposal = proposal,
        ExecutionOutput = output
    };

    public static McpProposalExecutionResult Fail(int statusCode, string errorCode, string message, McpProposalDetailDto? proposal = null) => new()
    {
        Succeeded = false,
        StatusCode = statusCode,
        ErrorCode = errorCode,
        ErrorMessage = message,
        Proposal = proposal
    };
}
