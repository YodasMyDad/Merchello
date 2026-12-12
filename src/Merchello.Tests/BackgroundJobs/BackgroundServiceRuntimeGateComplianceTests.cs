using System.Reflection;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Presence.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.BackgroundJobs;

/// <summary>
/// S14-05: Architecture compliance guardrail across all Merchello <see cref="BackgroundService"/>
/// hosted jobs plus live smoke-execution tests for core financial/lifecycle background jobs.
/// </summary>
public class BackgroundServiceRuntimeGateComplianceTests
{
    /// <summary>
    /// Jobs that operate strictly on in-memory SignalR state (no database access) and therefore do not
    /// require <c>WaitForSchedulingNodeAsync</c> or <c>ISeedDataInstallationState</c>.
    /// </summary>
    private static readonly HashSet<string> InMemoryOnlyJobs = new(StringComparer.Ordinal)
    {
        nameof(PresenceCleanupHostedService)
    };

    [Fact]
    public void S14_05_AllMerchelloBackgroundServices_UseHostedServiceRuntimeGateAndSeedSafety()
    {
        var repoRoot = FindRepoRoot();
        var assemblies = new[]
        {
            typeof(UnpaidInvoiceExpirationJob).Assembly,
            typeof(PresenceCleanupHostedService).Assembly
        };

        var jobTypes = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(BackgroundService).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        jobTypes.Count.ShouldBeGreaterThanOrEqualTo(24);

        var allSourceFiles = Directory
            .GetFiles(Path.Combine(repoRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .GroupBy(f => Path.GetFileName(f)!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var violations = new List<string>();
        foreach (var jobType in jobTypes)
        {
            var expectedFileName = $"{jobType.Name}.cs";
            if (!allSourceFiles.TryGetValue(expectedFileName, out var sourcePath))
            {
                violations.Add($"{jobType.Name}: source file '{expectedFileName}' not found.");
                continue;
            }

            var source = StripComments(File.ReadAllText(sourcePath));

            // Every BackgroundService must isolate its execution loop via HostedServiceRuntimeGate.RunIsolatedAsync
            if (!source.Contains("HostedServiceRuntimeGate.RunIsolatedAsync", StringComparison.Ordinal))
            {
                violations.Add($"{jobType.Name}: missing HostedServiceRuntimeGate.RunIsolatedAsync in ExecuteAsync.");
            }

            if (InMemoryOnlyJobs.Contains(jobType.Name))
            {
                continue;
            }

            // Every DB/filesystem job must gate on Umbraco RunLevel / Scheduling node before executing work
            var hasRuntimeGate =
                source.Contains("WaitForSchedulingNodeAsync", StringComparison.Ordinal) ||
                source.Contains("WaitForRunLevelAsync", StringComparison.Ordinal);
            if (!hasRuntimeGate)
            {
                violations.Add($"{jobType.Name}: missing HostedServiceRuntimeGate WaitForSchedulingNodeAsync / WaitForRunLevelAsync gate.");
            }

            // Every DB/filesystem job must respect ISeedDataInstallationState.IsInstalling
            if (!source.Contains("IsInstalling", StringComparison.Ordinal))
            {
                violations.Add($"{jobType.Name}: missing ISeedDataInstallationState.IsInstalling guard.");
            }

            // Every DB/filesystem job must create per-iteration DI scopes via IServiceScopeFactory
            var hasScopeFactoryParam = jobType
                .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(IServiceScopeFactory)));
            if (!hasScopeFactoryParam)
            {
                violations.Add($"{jobType.Name}: must inject IServiceScopeFactory rather than captive scoped services.");
            }
        }

        violations.ShouldBeEmpty(string.Join(Environment.NewLine, violations));
    }

    public static TheoryData<string> FinancialJobNames =>
    [
        nameof(UnpaidInvoiceExpirationJob),
        nameof(GiftCardExpirationJob),
        nameof(DraftOrderExpiryJob),
        nameof(InvoiceReminderJob),
        nameof(DiscountStatusJob)
    ];

    [Theory]
    [MemberData(nameof(FinancialJobNames))]
    public async Task S14_05_FinancialBackgroundJobs_StopCleanlyWhenNotSchedulingNodeOrCancelled(string jobName)
    {
        var scopeFactoryMock = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        var seedState = Mock.Of<ISeedDataInstallationState>(s => s.IsInstalling == false);

        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(r => r.Level).Returns(RuntimeLevel.Run);

        // Every job sleeps 30 s - 5 min after its gate, so "no scope after a short wait" proves nothing about the
        // gate. Instead require the job to consult the server role before doing anything else, then stand by on a
        // Subscriber without opening any DB scope, and stop cleanly on cancellation.
        var roleConsulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriberRole = new Mock<IServerRoleAccessor>();
        subscriberRole.SetupGet(r => r.CurrentServerRole)
            .Returns(() =>
            {
                roleConsulted.TrySetResult();
                return ServerRole.Subscriber;
            });

        using var job = CreateFinancialJob(jobName, scopeFactoryMock.Object, seedState, runtimeState.Object, subscriberRole.Object);

        await job.StartAsync(CancellationToken.None);

        // Hang guard only: the role read happens before the job's first sleep, or never if the gate is missing
        await roleConsulted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await job.StopAsync(CancellationToken.None);
        (job.ExecuteTask is not null).ShouldBeTrue();
        await job.ExecuteTask!;
        job.ExecuteTask.IsCompletedSuccessfully.ShouldBeTrue();

        subscriberRole.VerifyGet(r => r.CurrentServerRole, Times.AtLeastOnce);
        scopeFactoryMock.Verify(f => f.CreateScope(), Times.Never);
    }

    [Theory]
    [InlineData(ServerRole.Subscriber)]
    [InlineData(ServerRole.Unknown)]
    public async Task WaitForSchedulingNodeAsync_OnNonSchedulingRole_StandsByUntilCancelledAndReturnsFalse(ServerRole role)
    {
        var runtimeState = Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run);
        var roleAccessor = new Mock<IServerRoleAccessor>();
        roleAccessor.SetupGet(r => r.CurrentServerRole).Returns(role);
        using var cts = new CancellationTokenSource();

        var wait = HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
            runtimeState,
            roleAccessor.Object,
            NullLogger.Instance,
            "gate-test",
            cts.Token);

        // The role is re-checked on a 10 s timer, so the wait is still pending however long this takes to get here
        roleAccessor.VerifyGet(r => r.CurrentServerRole, Times.AtLeastOnce);
        wait.IsCompleted.ShouldBeFalse();

        await cts.CancelAsync();
        (await wait).ShouldBeFalse();
    }

    [Theory]
    [InlineData(ServerRole.SchedulingPublisher)]
    [InlineData(ServerRole.Single)]
    public async Task WaitForSchedulingNodeAsync_OnSchedulingRole_ReturnsTrue(ServerRole role)
    {
        var runtimeState = Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run);
        var roleAccessor = new Mock<IServerRoleAccessor>();
        roleAccessor.SetupGet(r => r.CurrentServerRole).Returns(role);

        var wait = HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
            runtimeState,
            roleAccessor.Object,
            NullLogger.Instance,
            "gate-test",
            CancellationToken.None);

        wait.IsCompleted.ShouldBeTrue();
        (await wait).ShouldBeTrue();
        roleAccessor.VerifyGet(r => r.CurrentServerRole, Times.AtLeastOnce);
    }

    [Fact]
    public async Task WaitForSchedulingNodeAsync_BeforeRuntimeLevelRun_WaitsWithoutConsultingRoleAndReturnsFalseOnCancel()
    {
        var runtimeState = Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Boot);
        var roleAccessor = new Mock<IServerRoleAccessor>();
        roleAccessor.SetupGet(r => r.CurrentServerRole).Returns(ServerRole.Single);
        using var cts = new CancellationTokenSource();

        var wait = HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
            runtimeState,
            roleAccessor.Object,
            NullLogger.Instance,
            "gate-test",
            cts.Token);

        wait.IsCompleted.ShouldBeFalse();
        await cts.CancelAsync();
        (await wait).ShouldBeFalse();
        roleAccessor.VerifyGet(r => r.CurrentServerRole, Times.Never);
    }

    private static BackgroundService CreateFinancialJob(
        string jobName,
        IServiceScopeFactory scopeFactory,
        ISeedDataInstallationState seedState,
        IRuntimeState runtimeState,
        IServerRoleAccessor serverRoleAccessor) => jobName switch
    {
        nameof(UnpaidInvoiceExpirationJob) => new UnpaidInvoiceExpirationJob(
            scopeFactory,
            seedState,
            Options.Create(new CheckoutSettings()),
            runtimeState,
            NullLogger<UnpaidInvoiceExpirationJob>.Instance,
            serverRoleAccessor),
        nameof(GiftCardExpirationJob) => new GiftCardExpirationJob(
            scopeFactory,
            seedState,
            runtimeState,
            NullLogger<GiftCardExpirationJob>.Instance,
            serverRoleAccessor),
        nameof(DraftOrderExpiryJob) => new DraftOrderExpiryJob(
            scopeFactory,
            seedState,
            runtimeState,
            NullLogger<DraftOrderExpiryJob>.Instance,
            serverRoleAccessor),
        nameof(InvoiceReminderJob) => new InvoiceReminderJob(
            scopeFactory,
            seedState,
            Options.Create(new InvoiceReminderSettings()),
            runtimeState,
            NullLogger<InvoiceReminderJob>.Instance,
            serverRoleAccessor),
        nameof(DiscountStatusJob) => new DiscountStatusJob(
            scopeFactory,
            seedState,
            runtimeState,
            NullLogger<DiscountStatusJob>.Instance,
            serverRoleAccessor),
        _ => throw new ArgumentOutOfRangeException(nameof(jobName), jobName, "Unknown job.")
    };

    /// <summary>
    /// Removes comments so a guard satisfied only by a comment (or an XML doc mention) is still reported.
    /// </summary>
    private static string StripComments(string source)
    {
        var withoutBlockComments = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(withoutBlockComments, @"^\s*//.*$", string.Empty, RegexOptions.Multiline);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Merchello.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/Merchello.sln.");
    }
}
