using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// Keeps the message of every exception that a step throws, because the workflow only keeps its final status.
/// </summary>
public sealed class StepFailureRecorder : IWorkflowStepMiddleware
{
    public List<string> Messages { get; } = [];

    public async Task<ExecutionResult> HandleAsync(
        IStepExecutionContext context,
        IStepBody body,
        WorkflowStepDelegate next)
    {
        try
        {
            return await next();
        }
        catch (Exception ex)
        {
            Messages.Add((ex.InnerException ?? ex).Message);
            throw;
        }
    }
}
