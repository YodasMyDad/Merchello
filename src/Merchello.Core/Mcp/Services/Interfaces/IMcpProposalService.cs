using System.Text.Json;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Shared.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Services.Interfaces;

public interface IMcpProposalService
{
    Task<CrudResult<McpProposalDetailDto>> StageAsync(
        McpActionKind actionKind,
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default);

    Task<McpProposalExecutionResult> ExecuteAsync(
        Guid proposalId,
        string? typedConfirmation,
        IUser currentUser,
        string baseUrl,
        CancellationToken ct = default);

    Task<McpProposalExecutionResult> CancelAsync(
        Guid proposalId,
        IUser currentUser,
        CancellationToken ct = default);

    Task<McpProposalExecutionResult> CompleteProviderHandoffAsync(
        Guid proposalId,
        CompleteProviderHandoffDto request,
        IUser currentUser,
        string baseUrl,
        CancellationToken ct = default);

    Task<McpProposalPageDto> QueryProposalsAsync(
        McpProposalQueryParameters parameters,
        CancellationToken ct = default);

    Task<McpProposalDetailDto?> GetProposalAsync(
        Guid proposalId,
        CancellationToken ct = default);

    Task<McpProposalDetailDto?> GetProposalForUserAsync(
        Guid proposalId,
        IUser currentUser,
        CancellationToken ct = default) => GetProposalAsync(proposalId, ct);
}
