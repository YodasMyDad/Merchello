using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;

namespace Merchello.Tests.Customers;

/// <summary>
/// A member store that only says whether the member confirmed the address.
/// </summary>
internal sealed class FakeConfirmedAddresses : ICheckoutMemberService
{
    public bool IsConfirmed { get; set; }

    public Task<bool> HasConfirmedEmailAsync(Guid memberKey, string email, CancellationToken ct = default) => Task.FromResult(IsConfirmed);

    public Task<CheckEmailResultDto> CheckEmailAsync(string email, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<ValidatePasswordResultDto> ValidatePasswordAsync(string password, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<SignInResultDto> SignInAsync(string email, string password, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Guid?> CreateMemberAsync(CreateCheckoutMemberParameters parameters, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Guid?> GetOrEnsureMemberGroupAsync(CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Guid?> GetMemberKeyByEmailAsync(string email, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<ForgotPasswordResultDto> InitiatePasswordResetAsync(string email, string? resetBaseUrl = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<ValidateResetTokenResultDto> ValidateResetTokenAsync(string email, string token, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<ResetPasswordResultDto> ResetPasswordAsync(ResetPasswordParameters parameters, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task SignOutAsync(CancellationToken ct = default) => throw new NotSupportedException();
}
