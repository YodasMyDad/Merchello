using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// Shows a test each step just before it runs, with everything the engine knows at that moment.
/// </summary>
public sealed class StepObserver : IWorkflowStepMiddleware
{
    public Action<IStepExecutionContext>? OnStep { get; set; }

    public Task<ExecutionResult> HandleAsync(IStepExecutionContext context, IStepBody body, WorkflowStepDelegate next)
    {
        OnStep?.Invoke(context);
        return next();
    }
}
