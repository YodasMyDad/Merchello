using System.ComponentModel.DataAnnotations.Schema;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// Base configuration entity for all provider types.
/// Consolidates provider configuration tables into a single store.
/// </summary>
public abstract class ProviderConfiguration
{
    /// <summary>
    /// Unique identifier.
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Optional store identifier. Null represents a Global/shared provider configuration inherited by all stores unless overridden.
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Provider key/alias (unique per provider type).
    /// </summary>
    public string ProviderKey { get; set; } = string.Empty;

    /// <summary>
    /// Display name for this provider configuration.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Whether this provider configuration is enabled/active.
    /// </summary>
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Sort order for display.
    /// </summary>
    public int SortOrder { get; set; }

    /// <summary>
    /// JSON-serialized configuration values. Null on a loaded store override that uses the global settings.
    /// </summary>
    public string? SettingsJson { get; set; }

    /// <summary>
    /// True when the provider runs in the current store on the global settings (credentials, endpoint and test mode).
    /// Set by the provider managers when they load the row; not stored.
    /// </summary>
    [NotMapped]
    public bool UsesGlobalConfiguration { get; internal set; }

    /// <summary>
    /// True when a global configuration exists that the current store can use. Not stored.
    /// </summary>
    [NotMapped]
    public bool HasGlobalConfiguration { get; internal set; }

    /// <summary>
    /// Keys (never values) that the global configuration fills in. Not stored.
    /// </summary>
    [NotMapped]
    public IReadOnlyCollection<string> GlobalConfigurationKeys { get; internal set; } = [];

    /// <summary>
    /// True when the stored settings cannot be decrypted or read. They stay the store's own: the global settings never
    /// take their place, and a provider that needs credentials does not run. Not stored.
    /// </summary>
    [NotMapped]
    public bool HasUnreadableConfiguration { get; set; }

    /// <summary>
    /// True when an older version saved this store override without settings, the provider therefore runs without them,
    /// and the global settings differ from its defaults. Staff must choose; until then nothing changes. Not stored.
    /// </summary>
    [NotMapped]
    public bool NeedsSettingsChoice { get; internal set; }

    /// <summary>
    /// True when the provider is switched on in this store, but must not run because its settings cannot be read. Not stored.
    /// </summary>
    [NotMapped]
    internal bool CannotRun { get; set; }

    /// <summary>
    /// Set before saving when nobody chose other settings: a row that exists keeps the settings and test mode it has at
    /// that moment. Not stored.
    /// </summary>
    [NotMapped]
    internal bool KeepsSettingsInUse { get; set; }

    /// <summary>
    /// The store that owns the credentials in use, or null when they are the global ones. Use this, not
    /// <see cref="StoreId"/>, to decide who may use the credentials or which account a saved card belongs to.
    /// </summary>
    [NotMapped]
    public Guid? CredentialsStoreId => UsesGlobalConfiguration ? null : StoreId;

    /// <summary>
    /// Date this record was created.
    /// </summary>
    public DateTime CreateDate { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Date this record was last updated.
    /// </summary>
    public DateTime UpdateDate { get; set; } = DateTime.UtcNow;
}
