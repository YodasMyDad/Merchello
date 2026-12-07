using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.Shared;

public class HostedServiceRuntimeGateTests
{
    [Fact]
    public async Task RunIsolatedAsync_DoesNotFlowAsyncLocalAcrossAsyncBoundary()
    {
        var ambient = new AsyncLocal<string?> { Value = "ambient-value" };
        string? observed = null;

        await HostedServiceRuntimeGate.RunIsolatedAsync(async _ =>
        {
            await Task.Yield();
            observed = ambient.Value;
        }, CancellationToken.None);

        observed.ShouldBeNull();
        ambient.Value.ShouldBe("ambient-value");
    }

    [Theory]
    [InlineData(ServerRole.Single, true)]
    [InlineData(ServerRole.SchedulingPublisher, true)]
    [InlineData(ServerRole.Subscriber, false)]
    [InlineData(ServerRole.Unknown, false)]
    public void IsSchedulingNode_MatchesExpectedServerRoles(ServerRole role, bool expected)
    {
        var accessor = new Mock<IServerRoleAccessor>();
        accessor.Setup(x => x.CurrentServerRole).Returns(role);

        HostedServiceRuntimeGate.IsSchedulingNode(accessor.Object).ShouldBe(expected);
        HostedServiceRuntimeGate.ShouldExecuteTick(accessor.Object, NullLogger.Instance, "TestJob").ShouldBe(expected);
    }

    [Fact]
    public void IsSchedulingNode_NullAccessor_DefaultsToTrue()
    {
        HostedServiceRuntimeGate.IsSchedulingNode(null).ShouldBeTrue();
        HostedServiceRuntimeGate.ShouldExecuteTick(null, NullLogger.Instance, "TestJob").ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSchedulingNodeAsync_ReturnsTrueImmediatelyOnSchedulingPublisher()
    {
        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.Setup(x => x.Level).Returns(RuntimeLevel.Run);
        var accessor = new Mock<IServerRoleAccessor>();
        accessor.Setup(x => x.CurrentServerRole).Returns(ServerRole.SchedulingPublisher);

        var allowed = await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
            runtimeState.Object,
            accessor.Object,
            NullLogger.Instance,
            "TestJob",
            CancellationToken.None);

        allowed.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSchedulingNodeAsync_StandsByOnSubscriberAndReturnsFalseWhenCancelled()
    {
        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.Setup(x => x.Level).Returns(RuntimeLevel.Run);
        var accessor = new Mock<IServerRoleAccessor>();
        accessor.Setup(x => x.CurrentServerRole).Returns(ServerRole.Subscriber);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        var allowed = await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
            runtimeState.Object,
            accessor.Object,
            NullLogger.Instance,
            "TestJob",
            cts.Token);

        allowed.ShouldBeFalse();
    }
}
