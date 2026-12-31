using System.Globalization;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.Customers;

/// <summary>
/// Searches the whole database for a text, to prove that an erasure left nothing behind.
/// </summary>
internal static class DatabaseText
{
    /// <summary>Scans every string column of every table in the relational model for <paramref name="marker"/>.</summary>
    public static async Task<List<string>> FindColumnsContainingAsync(MerchelloDbContext db, string marker)
    {
        List<string> hits = [];
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        try
        {
            foreach (var table in db.Model.GetRelationalModel().Tables)
            {
                foreach (var column in table.Columns.Where(c => c.ProviderClrType == typeof(string)))
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"SELECT COUNT(*) FROM \"{table.Name}\" WHERE \"{column.Name}\" LIKE @marker";
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "@marker";
                    parameter.Value = $"%{marker}%";
                    command.Parameters.Add(parameter);

                    var count = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                    if (count > 0)
                    {
                        hits.Add($"{table.Name}.{column.Name}");
                    }
                }
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        return hits;
    }
}
