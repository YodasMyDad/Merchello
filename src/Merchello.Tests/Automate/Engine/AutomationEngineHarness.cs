using System.Reflection;
using Merchello.Automate.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Settings;
using Umbraco.Cms.Core.Events;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// Runs an automation through the installed Umbraco Automate compiler and its workflow engine, with
/// Merchello's step middleware. Only the run history, connections and events are left out.
/// </summary>
public sealed class AutomationEngineHarness : IAsyncDisposable
{
    private static readonly Assembly AutomateAssembly = typeof(ActionContext).Assembly;

    private readonly ServiceProvider _services;

    private readonly StepFailureRecorder _failures = new();

    private readonly StepObserver _observer = new();

    public AutomationEngineHarness(
        Func<ActionInfrastructure, IAction[]> createActions,
        params IActionMiddleware[] middleware)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton<IConfiguration>(Configuration);
        services.AddOptions<ExecutionOptions>();
        services.AddWorkflow();
        FindType("Umbraco.Automate.Extensions.WorkflowErrorHandlerServiceCollectionExtensions")
            .GetMethod("ReplaceWorkflowRetryHandler", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, [services]);
        services.AddWorkflowStepMiddleware<AutomationLoopRoundStepMiddleware>();
        services.AddSingleton<IWorkflowStepMiddleware>(_failures);
        services.AddSingleton<IWorkflowStepMiddleware>(_observer);

        services.AddSingleton(Mock.Of<IEventAggregator>());
        services.AddSingleton(Mock.Of<IConnectionService>());
        AddInternal(services, "Umbraco.Automate.Core.Settings.ConfigurationReferenceResolver", typeof(IConfigurationReferenceResolver));
        AddInternal(services, "Umbraco.Automate.Core.Settings.EditableModelResolver", typeof(IEditableModelResolver));
        AddInternal(services, "Umbraco.Automate.Core.Execution.DefaultStepErrorClassifier", FindType("Umbraco.Automate.Core.Execution.IStepErrorClassifier"));
        AddInternal(services, "Umbraco.Automate.Core.Actions.Middleware.ActionMiddlewarePipeline");
        AddInternal(services, "Umbraco.Automate.Core.Execution.ControlFlow.ForEachCollectionCache");
        AddInternal(services, "Umbraco.Automate.Core.Execution.StepOutputHydrationCache");
        AddInternal(services, "Umbraco.Automate.Core.Bindings.SettingsBindingResolver");
        AddInternal(services, "Umbraco.Automate.Core.Diagnostics.AutomateMetrics");
        AddInternal(services, "Umbraco.Automate.Core.Execution.WorkflowCompiler");
        services.AddSingleton<BindingEvaluator>();
        services.AddSingleton<ConditionEvaluator>();
        services.AddSingleton<ActionInfrastructure>();
        services.AddSingleton<ControlFlowInfrastructure>();

        var runRepositoryType = FindType("Umbraco.Automate.Core.Runs.IAutomationRunRepository");
        services.AddSingleton(runRepositoryType, DispatchProxy.Create(runRepositoryType, typeof(DefaultReturningProxy)));

        services.AddSingleton(new BindingFilterCollection(() => []));
        services.AddSingleton(new ActionMiddlewareCollection(() => middleware));
        services.AddSingleton(sp => new ActionCollection(() => createActions(sp.GetRequiredService<ActionInfrastructure>())));
        services.AddSingleton(sp =>
        {
            var infrastructure = sp.GetRequiredService<ControlFlowInfrastructure>();
            return new ControlFlowCollection(() =>
            [
                new ForEachControlFlow(infrastructure),
                new WhileControlFlow(infrastructure),
                new ParallelControlFlow(infrastructure)
            ]);
        });

        _services = services.BuildServiceProvider();
    }

    /// <summary>
    /// The values that a setting can refer to, for example <c>$Umbraco:Automate:Variables:Name</c>.
    /// </summary>
    public ConfigurationManager Configuration { get; } = new();

    /// <summary>
    /// Reads stored settings as the installed Umbraco Automate does.
    /// </summary>
    public IEditableModelResolver SettingsResolver => _services.GetRequiredService<IEditableModelResolver>();

    /// <summary>
    /// The actions, with settings that are read exactly as in a running automation.
    /// </summary>
    public ActionCollection Actions => _services.GetRequiredService<ActionCollection>();

    /// <summary>
    /// The message of every step failure, retried ones included.
    /// </summary>
    public IReadOnlyList<string> FailureMessages => _failures.Messages;

    /// <summary>
    /// The automation of the last run, as Umbraco Automate compiled it.
    /// </summary>
    public WorkflowDefinition? Definition { get; private set; }

    /// <summary>
    /// Called just before each step runs, retries included.
    /// </summary>
    public Action<IStepExecutionContext>? OnStep
    {
        get => _observer.OnStep;
        set => _observer.OnStep = value;
    }

    /// <summary>
    /// Runs the automation to its end and returns the workflow with its final status.
    /// </summary>
    public async Task<WorkflowInstance> RunAsync(
        Automation automation,
        Dictionary<string, object?>? triggerOutput = null,
        Guid? runId = null)
    {
        var compiler = _services.GetRequiredService(FindType("Umbraco.Automate.Core.Execution.WorkflowCompiler"));
        var workflowId = $"automation-{Guid.NewGuid():N}";
        var definition = (WorkflowDefinition)compiler.GetType().GetMethod("Compile")!.Invoke(compiler, [automation, workflowId])!;
        foreach (var step in definition.Steps)
        {
            step.RetryInterval = TimeSpan.FromMilliseconds(1);
        }

        Definition = definition;
        _services.GetRequiredService<IWorkflowRegistry>().RegisterWorkflow(definition);

        return await _services.GetRequiredService<ISyncWorkflowRunner>().RunWorkflowSync(
            workflowId,
            definition.Version,
            new AutomationWorkflowData
            {
                RunId = runId ?? Guid.NewGuid(),
                AutomationId = automation.Id,
                AutomationAlias = automation.Alias,
                TriggerOutput = triggerOutput ?? []
            },
            reference: null!,
            TimeSpan.FromSeconds(60));
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    private static Type FindType(string fullName) => AutomateAssembly.GetType(fullName, throwOnError: true)!;

    private static void AddInternal(IServiceCollection services, string typeName, Type? serviceType = null) =>
        services.AddSingleton(serviceType ?? FindType(typeName), FindType(typeName));
}
