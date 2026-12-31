using Merchello.Tests.TestInfrastructure.Databases;
using Shouldly;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>A server that is too busy for a moment must not fail a whole run, and a real fault must not be hidden.</summary>
public class SetUpRetryTests
{
    private const int TimeOut = -2;
    private const int LoginFailed = 18456;
    private readonly SetUpRetry _retry = new(attempts: 3, pause: TimeSpan.Zero);
    private int _attempts;

    [Theory]
    [InlineData(TimeOut)]
    [InlineData(1205)]
    [InlineData(1807)]
    public void ServerThatIsBusyForAMoment_IsAskedAgain(int error)
    {
        _retry.Run(() => ++_attempts < 3 ? throw new InvalidOperationException("Wrapped", SqlServerDeadlock.CreateException(error)) : "database")
            .ShouldBe("database");

        _attempts.ShouldBe(3);
    }

    [Fact]
    public void RealFault_IsThrownAtOnce()
    {
        Should.Throw<InvalidOperationException>(() => _retry.Run(() => Fail(new InvalidOperationException("Missing table"))));
        _attempts.ShouldBe(1);

        Should.Throw<Microsoft.Data.SqlClient.SqlException>(() => _retry.Run(() => Fail(SqlServerDeadlock.CreateException(LoginFailed))));
        _attempts.ShouldBe(2);
    }

    [Fact]
    public void ServerThatStaysAway_FailsEverySetUpButIsAskedOnlyOnceEachTime_UntilItIsBack()
    {
        for (var expected = 3; expected <= 5; expected++)
        {
            Should.Throw<Microsoft.Data.SqlClient.SqlException>(() => _retry.Run(() => Fail(SqlServerDeadlock.CreateException(TimeOut))));
            _attempts.ShouldBe(expected);
        }

        _retry.Run(() => "database").ShouldBe("database");

        _attempts = 0;
        _retry.Run(() => ++_attempts < 3 ? throw SqlServerDeadlock.CreateException(TimeOut) : "database").ShouldBe("database");
    }

    [Theory]
    [InlineData(null, null, false, true)]
    [InlineData(" ", "false", false, true)]
    [InlineData("Server=x", null, false, false)]
    [InlineData(null, "true", false, false)]
    [InlineData(null, null, true, false)]
    public void SqlServerTest_IsSkippedUnlessAServerWasAskedFor(string? connectionString, string? ci, bool usesSqlServer, bool isSkipped)
    {
        var reason = SqlServerTestServer.GetSkipReason(connectionString, ci, usesSqlServer);

        (reason is not null).ShouldBe(isSkipped);
        reason?.ShouldContain(SqlServerTestServer.ConnectionStringVariable);
    }

    private string Fail(Exception error)
    {
        _attempts++;
        throw error;
    }
}
