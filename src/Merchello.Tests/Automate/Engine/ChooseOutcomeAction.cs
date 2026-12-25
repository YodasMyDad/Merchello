using Umbraco.Automate.Core.Actions;

namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// A step that does nothing, or chooses the connection to follow as an If step does.
/// </summary>
[Action(ActionAlias, "Choose outcome")]
public sealed class ChooseOutcomeAction(ActionInfrastructure infrastructure, Func<ActionContext, string?> choose)
    : ActionBase<RecordWorkSettings, RecordWorkOutput>(infrastructure)
{
    public const string ActionAlias = "tests.chooseOutcome";

    public override Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken) =>
        Task.FromResult(choose(context) is { } outcome ? ActionResult.SuccessWithOutcome(outcome) : ActionResult.Success());
}
