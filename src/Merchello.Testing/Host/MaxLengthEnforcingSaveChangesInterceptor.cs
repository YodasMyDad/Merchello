using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Testing.Host;

/// <summary>
/// EF Core interceptor that enforces <c>HasMaxLength(N)</c> metadata on the value actually written to the
/// column before <c>SaveChanges</c>/<c>SaveChangesAsync</c>: <see cref="string"/> and <see cref="byte"/>[]
/// properties directly, and value-converted properties (JSON columns, enum-to-string) after applying their
/// value converter. SQLite maps bounded string columns to unbounded <c>TEXT</c>; registering this interceptor
/// in SQLite test hosts surfaces SQL Server truncation failures (<c>SqlException 2628</c>) during tests.
/// </summary>
public sealed class MaxLengthEnforcingSaveChangesInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        EnforceMaxLengths(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        EnforceMaxLengths(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static void EnforceMaxLengths(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            foreach (var property in entry.Properties)
            {
                if (property.CurrentValue is null)
                {
                    continue;
                }

                var maxLength = property.Metadata.GetMaxLength();
                if (!maxLength.HasValue || maxLength.Value <= 0)
                {
                    continue;
                }

                var actualLength = GetProviderValueLength(property);
                if (actualLength > maxLength.Value)
                {
                    var tableName = entry.Metadata.GetTableName() ?? entry.Metadata.ClrType.Name;
                    var columnName = property.Metadata.GetColumnName() ?? property.Metadata.Name;
                    throw new DbUpdateException(
                        $"String or binary data would be truncated in table '{tableName}', column '{columnName}'. " +
                        $"Max length is {maxLength.Value}, actual length is {actualLength}.");
                }
            }
        }
    }

    /// <summary>
    /// Measures the value as the database provider receives it, so a bounded column backed by a value
    /// converter is checked against its serialised form rather than skipped for not being a CLR string.
    /// </summary>
    private static int? GetProviderValueLength(PropertyEntry property)
    {
        var converter = property.Metadata.GetValueConverter() ?? property.Metadata.FindTypeMapping()?.Converter;
        var providerValue = converter is null
            ? property.CurrentValue
            : converter.ConvertToProvider(property.CurrentValue);

        return providerValue switch
        {
            string stringValue => stringValue.Length,
            byte[] bytesValue => bytesValue.Length,
            _ => null
        };
    }
}
