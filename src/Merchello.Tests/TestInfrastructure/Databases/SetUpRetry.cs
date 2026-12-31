using Microsoft.Data.SqlClient;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// Runs the set-up of a test database again when it failed because the server was too busy. xUnit sets up a collection
/// once, so without this one time-out fails every test of the collection. Any other error is thrown at once.
/// </summary>
internal sealed class SetUpRetry(int attempts, TimeSpan pause)
{
    /// <summary>
    /// Time-outs, lost or refused connections, locks held by another set-up (1205, 1222, 1807, 5061) and a server that is
    /// still starting (17142, 17187).
    /// </summary>
    private static readonly HashSet<int> TooBusy =
        [-2, -1, 2, 40, 53, 64, 121, 233, 258, 1205, 1222, 1807, 5061, 10053, 10054, 10060, 10061, 17142, 17187];

    private volatile bool _hasGivenUp;

    /// <param name="setUp">The whole set-up. It must start from nothing each time.</param>
    public T Run<T>(Func<T> setUp)
    {
        // Once the server stayed away for a whole set-up, each next one gets a single try. Otherwise a run without a
        // server would take hours to fail. The error is never remembered: a server that is back is used again.
        var attemptsNow = _hasGivenUp ? 1 : attempts;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var result = setUp();
                _hasGivenUp = false;
                return result;
            }
            catch (Exception ex) when (IsTooBusy(ex))
            {
                if (attempt >= attemptsNow)
                {
                    _hasGivenUp = true;
                    throw;
                }

                Console.Error.WriteLine($"The set-up of a test database failed (attempt {attempt} of {attemptsNow}), trying again: {ex.GetBaseException().Message}");
                Thread.Sleep(pause);
            }
        }
    }

    internal static bool IsTooBusy(Exception? exception)
    {
        for (; exception != null; exception = exception.InnerException)
        {
            if (exception is SqlException sql && TooBusy.Contains(sql.Number))
            {
                return true;
            }
        }

        return false;
    }
}
