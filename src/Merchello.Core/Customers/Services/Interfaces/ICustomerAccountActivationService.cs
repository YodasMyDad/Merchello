using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// Manages merchant-initiated signed single-use account activation invitations so migrated or unlinked
/// customers can set a password and securely claim their imported <see cref="Customer"/> record and order history
/// without weakening <see cref="ICustomerService.HasCustomerHistoryAsync"/> against unverified signups.
/// </summary>
public interface ICustomerAccountActivationService
{
    /// <summary>
    /// Gets store-scoped activation readiness counts and email template / website URL checks.
    /// </summary>
    Task<AccountActivationSummaryDto> GetSummaryAsync(CancellationToken ct = default);

    /// <summary>
    /// Issues signed single-use account activation invitations for explicit customer IDs, a segment,
    /// or a batch wave of eligible unlinked customers within the current store scope.
    /// </summary>
    Task<CrudResult<AccountActivationInviteResultDto>> SendInvitesAsync(
        SendAccountActivationInvitesParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Validates an activation token without consuming it (safe for GET requests and email link scanners).
    /// </summary>
    Task<ValidateAccountActivationTokenResult> ValidateTokenAsync(
        string token,
        CancellationToken ct = default);

    /// <summary>
    /// Redeems a valid single-use activation token: validates password complexity, creates an approved
    /// Umbraco Member in the configured customer group, atomically links <see cref="Customer.MemberKey"/>,
    /// consumes the single-use nonce, and optionally signs the shopper in.
    /// </summary>
    Task<CompleteAccountActivationResult> CompleteActivationAsync(
        CompleteAccountActivationParameters parameters,
        CancellationToken ct = default);
}
