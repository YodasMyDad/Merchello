using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// The one way the *ProviderManagers write a provider row. In a store it records on the row whether the store uses the
/// global settings or its own, so that a later change of the global settings cannot change what the row means. Create it
/// before the write scope opens.
/// </summary>
internal sealed class ProviderRowWriter
{
    private const int MaxAttempts = 5;

    private readonly Dictionary<string, (List<ProviderConfigurationField>? Fields, bool IsBuiltIn)> _providersByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string?> _protect;
    private readonly Func<string, string> _unprotect;

    private ProviderRowWriter(Func<string, string?> protect, Func<string, string> unprotect)
    {
        _protect = protect;
        _unprotect = unprotect;
    }

    /// <param name="loadProviders">Only called inside a store. Outside a store there is nothing to record.</param>
    public static async Task<ProviderRowWriter> CreateAsync(
        Guid? targetStoreId,
        Func<Task<IEnumerable<(string ProviderKey, bool IsBuiltIn, Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>> GetFields)>>> loadProviders,
        Func<string, string?> protect,
        Func<string, string> unprotect,
        CancellationToken cancellationToken)
    {
        var writer = new ProviderRowWriter(protect, unprotect);
        if (targetStoreId.HasValue)
        {
            foreach (var (providerKey, isBuiltIn, getFields) in await loadProviders())
            {
                writer._providersByKey[providerKey] = (await ProviderCredentialResolver.TryGetFieldsAsync(getFields, cancellationToken), isBuiltIn);
            }
        }

        return writer;
    }

    /// <summary>
    /// Runs a change of provider rows, and runs it again when somebody else saved the settings of one of them after it
    /// was read, or added the row that it wants to add. Without this, a switch that overlaps with saving a store's own
    /// credentials would replace them with "uses the global settings". <paramref name="change"/> must load its rows itself
    /// and save them with <see cref="SaveAsync"/>.
    /// </summary>
    public static Task<TResult> WriteAsync<TResult>(
        IEfCoreScope<MerchelloDbContext> scope,
        Func<MerchelloDbContext, Task<TResult>> change) =>
        scope.ExecuteWriteWithContextAsync(async db =>
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await change(db);
                }
                catch (DbUpdateException ex) when (attempt < MaxAttempts && (ex is SettingsChangedException || IsDuplicateRow(ex)))
                {
                    foreach (var entry in db.ChangeTracker.Entries<ProviderConfiguration>().ToList())
                    {
                        entry.State = EntityState.Detached;
                    }
                }
            }
        });

    /// <summary>
    /// Saves changed provider rows. Settings are only replaced when they are still the ones that were read.
    /// </summary>
    public static async Task SaveAsync(MerchelloDbContext db, CancellationToken cancellationToken)
    {
        var changedRows = db.ChangeTracker.Entries<ProviderConfiguration>()
            .Where(e => e.State == EntityState.Modified && e.Property(r => r.SettingsJson).IsModified)
            .OrderBy(e => e.Entity.Id)
            .ToList();
        foreach (var row in changedRows)
        {
            var settings = row.Property(r => r.SettingsJson);
            var savedRows = settings.OriginalValue == null
                ? await db.Database.ExecuteSqlAsync(
                    $"UPDATE [merchelloProviderConfigurations] SET [SettingsJson] = {settings.CurrentValue} WHERE [Id] = {row.Entity.Id} AND [SettingsJson] IS NULL",
                    cancellationToken)
                : await db.Database.ExecuteSqlAsync(
                    $"UPDATE [merchelloProviderConfigurations] SET [SettingsJson] = {settings.CurrentValue} WHERE [Id] = {row.Entity.Id} AND [SettingsJson] = {settings.OriginalValue}",
                    cancellationToken);
            if (savedRows == 0)
            {
                throw new SettingsChangedException();
            }

            settings.OriginalValue = settings.CurrentValue;
            settings.IsModified = false;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The switch of a store row that is created without an on/off choice, for example by changing the order. A provider
    /// that needs credentials keeps following the global switch. Any other provider keeps the state it has now, because
    /// only the store row's own switch counts for it.
    /// </summary>
    public bool IsNewRowEnabled(ProviderConfiguration global) =>
        global.IsEnabled || GetFields(global) is not { } fields || ProviderCredentialResolver.NeedsCredentials(fields);

    /// <summary>Makes a store row use the global settings. They are never copied to it.</summary>
    public void UseGlobal(ProviderConfiguration row)
    {
        if (row.StoreId.HasValue && !Read(row).HasGlobalMarker)
        {
            Mark(row, StoredProviderSettingsChoice.Global);
        }
    }

    /// <summary>Puts the settings that somebody saves on a row.</summary>
    /// <param name="settingsJson">The readable settings. Null or an empty object when none were given.</param>
    public void SetSettings(ProviderConfiguration row, string? settingsJson, bool isNewRow)
    {
        var isEmpty = StoredProviderSettings.Read(settingsJson) is { IsUnreadable: false, Values.Count: 0 };
        if (row.StoreId.HasValue && isEmpty && isNewRow)
        {
            UseGlobal(row);
            return;
        }

        if (!row.StoreId.HasValue || !isEmpty || Read(row).Choice == StoredProviderSettingsChoice.None)
        {
            row.SettingsJson = string.IsNullOrWhiteSpace(settingsJson) ? settingsJson : _protect(settingsJson);
        }

        RecordSettingsInUse(row);
    }

    /// <summary>
    /// Writes down which settings a store row of an older version uses. Does nothing on a row that already says so, or
    /// when only staff can tell (<see cref="ProviderConfiguration.NeedsSettingsChoice"/>): their notice must not go away.
    /// </summary>
    public void RecordSettingsInUse(ProviderConfiguration row)
    {
        if (!row.StoreId.HasValue || GetFields(row) is not { } fields)
        {
            return;
        }

        var stored = Read(row);
        if (stored.IsUnreadable || stored.Choice != StoredProviderSettingsChoice.None)
        {
            return;
        }

        if (ProviderCredentialResolver.UsesGlobal(stored, fields, IsBuiltIn(row)))
        {
            Mark(row, StoredProviderSettingsChoice.Global);
        }
        else if (stored.Values.Count == 0 && !ProviderCredentialResolver.NeedsCredentials(fields))
        {
            Mark(row, StoredProviderSettingsChoice.Own);
        }
    }

    /// <summary>
    /// Records an on/off choice, also when a store switches on a provider that is off globally and uses its settings.
    /// </summary>
    public void SetEnabled(ProviderConfiguration row, bool enabled, bool? isGlobalEnabled)
    {
        row.IsEnabled = enabled;
        RecordSettingsInUse(row);
        if (!row.StoreId.HasValue || Read(row) is not { HasGlobalMarker: true } stored)
        {
            return;
        }

        var choice = enabled && (isGlobalEnabled == false || stored.Choice == StoredProviderSettingsChoice.GlobalSwitchedOnHere)
            ? StoredProviderSettingsChoice.GlobalSwitchedOnHere
            : StoredProviderSettingsChoice.Global;
        if (choice != stored.Choice)
        {
            Mark(row, choice);
        }
    }

    /// <summary>
    /// True when a store row holds an account of the store's own, so that what was sent through it is not at the global one.
    /// </summary>
    public bool HasOwnAccount(ProviderConfiguration row)
    {
        var fields = GetFields(row);
        var stored = Read(row);
        if (ProviderCredentialResolver.UsesGlobal(stored, fields, IsBuiltIn(row)))
        {
            return false;
        }

        return fields == null
            ? stored.IsUnreadable || stored.Values.Count > 0
            : ProviderCredentialResolver.NeedsCredentials(fields) ||
              fields.Any(f => f.IsSensitive && !string.IsNullOrWhiteSpace(stored.Values.GetValueOrDefault(f.Key)));
    }

    /// <summary>
    /// The on/off switch of the global row, or null when there is none or the caller is not in a store.
    /// </summary>
    public static async Task<bool?> GetGlobalSwitchAsync<T>(
        MerchelloDbContext db,
        Guid? targetStoreId,
        string providerKey,
        CancellationToken cancellationToken) where T : ProviderConfiguration
    {
        if (!targetStoreId.HasValue)
        {
            return null;
        }

        var normalizedKey = providerKey.ToLowerInvariant();
        return await db.ProviderConfigurations
            .OfType<T>()
            .Where(c => c.StoreId == null && c.ProviderKey.ToLower() == normalizedKey)
            .Select(c => (bool?)c.IsEnabled)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Makes a store use the global settings. Its own ones are removed. Everything else on the store's row stays.
    /// </summary>
    public async Task UseGlobalAsync<T>(
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        Guid storeId,
        string providerKey,
        CancellationToken cancellationToken) where T : ProviderConfiguration
    {
        var normalizedKey = providerKey.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        await WriteAsync<bool>(scope, async db =>
        {
            var row = await db.ProviderConfigurations
                .OfType<T>()
                .FirstOrDefaultAsync(c => c.StoreId == storeId && c.ProviderKey.ToLower() == normalizedKey, cancellationToken);
            if (row != null)
            {
                UseGlobal(row);
                row.UpdateDate = DateTime.UtcNow;
                await SaveAsync(db, cancellationToken);
            }

            return true;
        });
        scope.Complete();
    }

    private StoredProviderSettings Read(ProviderConfiguration row) => StoredProviderSettings.Read(row.SettingsJson, _unprotect);

    private void Mark(ProviderConfiguration row, StoredProviderSettingsChoice choice) =>
        row.SettingsJson = _protect(StoredProviderSettings.ToJson(choice));

    private List<ProviderConfigurationField>? GetFields(ProviderConfiguration row) => _providersByKey.GetValueOrDefault(row.ProviderKey).Fields;

    private bool IsBuiltIn(ProviderConfiguration row) => _providersByKey.GetValueOrDefault(row.ProviderKey).IsBuiltIn;

    private static bool IsDuplicateRow(DbUpdateException exception) =>
        exception.InnerException?.Message is { } message &&
        (message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) || message.Contains("duplicate", StringComparison.OrdinalIgnoreCase));

    private sealed class SettingsChangedException()
        : DbUpdateException("Somebody else keeps changing the settings of this provider. Try again.");
}
