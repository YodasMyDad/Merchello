using Merchello.Core.Returns.Services;
using Merchello.Core.Shared.Locking;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

public class ReturnLockTests
{
    /// <summary>For example a site's handler that changes the return it was called for: it waits for itself.</summary>
    [Fact]
    public async Task AReturnThatStaysBusy_IsGivenUp_AndIsFreeAgainAfterwards()
    {
        var id = Guid.NewGuid();
        using (await ReturnService.AcquireReturnLockAsync(id, default))
        {
            await Should.ThrowAsync<LockBusyException>(() => ReturnService.AcquireReturnLockAsync(id, default, TimeSpan.FromMilliseconds(50)));
        }

        using var again = await ReturnService.AcquireReturnLockAsync(id, default, TimeSpan.FromMilliseconds(50));
        again.ShouldNotBeNull();
    }
}
