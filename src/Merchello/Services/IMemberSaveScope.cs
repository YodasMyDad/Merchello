namespace Merchello.Services;

/// <summary>
/// Runs work that saves an Umbraco member, such as creating an account or signing in.
/// </summary>
public interface IMemberSaveScope
{
    /// <summary>
    /// Runs the work so that another write to the database cannot get in between what Umbraco reads and what it saves.
    /// </summary>
    Task<T> RunAsync<T>(Func<Task<T>> save);

    /// <inheritdoc cref="RunAsync{T}(Func{Task{T}})" />
    async Task RunAsync(Func<Task> save) => await RunAsync(async () =>
    {
        await save();
        return true;
    });
}
