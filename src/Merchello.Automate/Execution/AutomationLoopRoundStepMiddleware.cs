using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Execution;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Merchello.Automate.Execution;

/// <summary>
/// Runs around every step of an automation and records which loop round it belongs to, so that Merchello's
/// payment actions can give each round its own idempotency key.
/// </summary>
internal sealed class AutomationLoopRoundStepMiddleware(
    IWorkflowRegistry registry,
    ILogger<AutomationLoopRoundStepMiddleware> logger) : IWorkflowStepMiddleware
{
    // Shared, because the engine creates the middleware again for each step.
    private static int _hasWarned;

    public async Task<ExecutionResult> HandleAsync(
        IStepExecutionContext context,
        IStepBody body,
        WorkflowStepDelegate next)
    {
        if (context.Workflow?.Data is not AutomationWorkflowData)
        {
            return await next();
        }

        if (AutomationRoundReader.ReadPositions(context.Item) is null && Interlocked.Exchange(ref _hasWarned, 1) == 0)
        {
            logger.LogWarning(
                "Merchello could not read the loop data of this Umbraco Automate version. Payment actions inside loops need an explicit idempotency key.");
        }

        var definition = registry.GetDefinition(context.Workflow.WorkflowDefinitionId, context.Workflow.Version);
        using (AutomationLoopRound.Begin(context, definition))
        {
            return await next();
        }
    }
}
