using System.Reflection;
using Microsoft.Data.SqlClient;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The error SQL Server gives to a deadlock victim. SqlClient has no public way to create a <see cref="SqlException"/>.
/// </summary>
internal static class SqlServerDeadlock
{
    public static SqlException CreateException()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var constructor = typeof(SqlError).GetConstructors(hidden).MinBy(c => c.GetParameters().Length)!;
        var error = constructor.Invoke([.. constructor.GetParameters().Select((p, i) =>
            i == 0 ? 1205 :
            p.ParameterType == typeof(string) ? "Deadlock victim" :
            p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)]);
        var errors = Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection).GetMethod("Add", hidden)!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", hidden, [typeof(SqlErrorCollection), typeof(string)])!
            .Invoke(null, [errors, "16.0"])!;
    }
}
