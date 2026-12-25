namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// A chain of steps in a made-up automation: some steps that do nothing, and then a container, the shared work step or
/// the end.
/// </summary>
public sealed record WorkflowPart(int Fillers, WorkflowContainer? Container, bool EndsInWork)
{
    /// <summary>
    /// Whether the merchant's connections lead from the part to the work step without passing through a container. A part
    /// that starts with a container counts what follows directly from it. This is the rule of the compiler.
    /// </summary>
    public bool IsConnectedToWork =>
        EndsInWork ||
        (Fillers == 0 && Container is { } container &&
            container.Branches.Append(container.Done).Any(part => part is { EndsInWork: true }));

    /// <summary>
    /// As <see cref="IsConnectedToWork"/>, and also when the part starts with a container whose own branches meet there.
    /// </summary>
    public bool ComesToWork => IsConnectedToWork || (Fillers == 0 && Container is { BranchesMeet: true });
}
