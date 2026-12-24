using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Automate.Core.Execution;

namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// Reports a failure the first time each action succeeds, as a timeout does when it strikes after the work was
/// saved. Umbraco Automate then runs the same step again.
/// </summary>
public sealed class FailAfterSuccessMiddleware(Func<ActionContext, string> identifyRound) : IActionMiddleware
{
    private readonly HashSet<string> _failedRounds = [];

    public int FailureCount => _failedRounds.Count;

    public async Task<ActionResult> ApplyAsync(
        ActionContext context,
        ActionMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        var result = await next(context, cancellationToken);
        return result.Status == ActionResultStatus.Success && _failedRounds.Add(identifyRound(context))
            ? ActionResult.Failed(new TimeoutException("The step timed out."), StepRunErrorCategory.Timeout)
            : result;
    }
}
