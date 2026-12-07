using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;

namespace Merchello.Services;

/// <summary>
/// Umbraco host implementation of <see cref="ICustomerMemberPrivacyService"/> using <see cref="IMemberService"/>.
/// </summary>
public class CustomerMemberPrivacyService(
    IMemberService memberService,
    ILogger<CustomerMemberPrivacyService> logger) : ICustomerMemberPrivacyService
{
    /// <inheritdoc />
    public Task<CustomerMemberAccountSummaryDto?> GetMemberSummaryAsync(Guid memberKey, CancellationToken ct = default)
    {
        if (memberKey == Guid.Empty)
        {
            return Task.FromResult<CustomerMemberAccountSummaryDto?>(null);
        }

        var member = memberService.GetById(memberKey);
        if (member == null)
        {
            return Task.FromResult<CustomerMemberAccountSummaryDto?>(null);
        }

        return Task.FromResult<CustomerMemberAccountSummaryDto?>(new CustomerMemberAccountSummaryDto
        {
            MemberKey = member.Key,
            Username = member.Username,
            Email = member.Email,
            Name = member.Name,
            IsApproved = member.IsApproved,
            IsLockedOut = member.IsLockedOut,
            CreateDate = member.CreateDate,
            LastLoginDate = member.LastLoginDate
        });
    }

    /// <inheritdoc />
    public Task<bool> DeleteMemberAsync(Guid memberKey, CancellationToken ct = default)
    {
        if (memberKey == Guid.Empty)
        {
            return Task.FromResult(false);
        }

        var member = memberService.GetById(memberKey);
        if (member == null)
        {
            return Task.FromResult(false);
        }

        memberService.Delete(member);
        logger.LogInformation("Deleted linked Umbraco Member {MemberKey} during GDPR customer erasure", memberKey);
        return Task.FromResult(true);
    }
}
