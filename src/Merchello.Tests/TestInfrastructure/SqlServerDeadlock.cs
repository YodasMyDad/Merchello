using System.Reflection;
using Microsoft.Data.SqlClient;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The error SQL Server gives to a deadlock victim, or another one by its number. SqlClient has no public way to create a <see cref="SqlException"/>.
/// </summary>
internal static class SqlServerDeadlock
{
    public static SqlException CreateException(int number = 1205, string message = "Deadlock victim")
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var constructor = typeof(SqlError).GetConstructors(hidden).MinBy(c => c.GetParameters().Length)!;
        var error = constructor.Invoke([.. constructor.GetParameters().Select((p, i) =>
            i == 0 ? number :
            p.ParameterType == typeof(string) ? message :
            p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)]);
        var errors = Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection).GetMethod("Add", hidden)!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", hidden, [typeof(SqlErrorCollection), typeof(string)])!
            .Invoke(null, [errors, "16.0"])!;
    }
}
