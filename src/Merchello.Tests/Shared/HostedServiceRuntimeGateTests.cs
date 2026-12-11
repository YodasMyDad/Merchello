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
        string? observedSyncPrefix = "unset";
        string? observedAfterYield = "unset";
        string? observedAfterDelay = "unset";
        string? observedAfterNestedAsync = "unset";
        string? observedAfterValueTask = "unset";
        string? observedAfterFileIo = "unset";

        var tempFile = Path.Combine(Path.GetTempPath(), $"merchello-runtime-gate-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(tempFile, "probe");

            await HostedServiceRuntimeGate.RunIsolatedAsync(async ct =>
            {
                observedSyncPrefix = ambient.Value;

                await Task.Yield();
                observedAfterYield = ambient.Value;

                await Task.Delay(1, ct);
                observedAfterDelay = ambient.Value;

                observedAfterNestedAsync = await ObserveNestedAsync(ambient, ct);

                await CompleteValueTaskAsync(ct);
                observedAfterValueTask = ambient.Value;

                _ = await File.ReadAllTextAsync(tempFile, ct);
                observedAfterFileIo = ambient.Value;
            }, CancellationToken.None);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }

        observedSyncPrefix.ShouldBeNull();
        observedAfterYield.ShouldBeNull();
        observedAfterDelay.ShouldBeNull();
        observedAfterNestedAsync.ShouldBeNull();
        observedAfterValueTask.ShouldBeNull();
        observedAfterFileIo.ShouldBeNull();
        ambient.Value.ShouldBe("ambient-value");
    }

    private static async Task<string?> ObserveNestedAsync(AsyncLocal<string?> ambient, CancellationToken ct)
    {
        await Task.Delay(1, ct);
        return ambient.Value;
    }

    private static async ValueTask CompleteValueTaskAsync(CancellationToken ct)
    {
        await Task.Delay(1, ct);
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
