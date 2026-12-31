using Merchello.Automate.Actions.Base;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// Takes its key as Merchello's money, stock and gift card actions do, and does its work once for each key.
/// </summary>
[Action(ActionAlias, "Record work")]
public sealed class RecordWorkAction(ActionInfrastructure infrastructure, IServiceScopeFactory scopes)
    : MerchelloActionBase<RecordWorkSettings, RecordWorkOutput>(infrastructure, scopes)
{
    public const string ActionAlias = "tests.recordWork";

    /// <summary>
    /// The key of each piece of work, in the order in which the work was done.
    /// </summary>
    public List<string> Work { get; } = [];

    /// <summary>
    /// Whether the step fails after its work was done, so that the engine runs it again.
    /// </summary>
    public Func<bool> FailsAfterItsWork { get; init; } = () => false;

    public override Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var key = ResolveIdempotencyKey(context, merchantKey: null, "work");
        if (!Work.Contains(key))
        {
            Work.Add(key);
        }

        return Task.FromResult(FailsAfterItsWork()
            ? ActionResult.Failed(new TimeoutException("The step timed out."), StepRunErrorCategory.Timeout)
            : Success(new RecordWorkOutput { Key = key }));
    }
}
