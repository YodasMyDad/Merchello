namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Lets a number of tasks go on at the same moment: each one waits until all of them have arrived. It blocks no thread
/// and has no time limit, because on a busy machine it can take half a minute until the last task gets a thread.
/// </summary>
public sealed class StartTogether(int count)
{
    private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _missing = count;

    public Task ArriveAsync()
    {
        if (Interlocked.Decrement(ref _missing) == 0)
        {
            _allArrived.SetResult();
        }

        return _allArrived.Task;
    }
}
