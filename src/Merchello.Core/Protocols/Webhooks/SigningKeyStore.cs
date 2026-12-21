using System.Security.Cryptography;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Protocols.Webhooks.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// Manages ECDSA signing keys for webhook signatures.
/// Keys are persisted in the database with Data Protection encryption at rest
/// and cached as ECParameters in memory so rotation never races with active signing.
/// </summary>
public class SigningKeyStore(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICacheService cacheService,
    ILogger<SigningKeyStore> logger,
    IProviderSettingsProtector? providerSettingsProtector = null) : ISigningKeyStore, IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _keyLock = new(1, 1);

    private sealed record CachedKeyEntry(ECParameters Parameters, DateTimeOffset? ExpiredAt);

    private static readonly TimeSpan CurrentKeyCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RotationGracePeriod = TimeSpan.FromDays(7);

    // In-memory cache of imported ECParameters (no shared disposable native ECDsa handles)
    private readonly Dictionary<string, CachedKeyEntry> _keyParametersCache = new(StringComparer.Ordinal);
    private string? _currentKeyId;
    private DateTimeOffset _currentKeyIdLoadedAt;
    private volatile bool _initialized;
    private volatile bool _cacheInvalidated;
    private volatile bool _disposed;

    /// <summary>
    /// Asynchronously clears in-memory cached key material so subsequent operations reload from the database.
    /// </summary>
    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        await _keyLock.WaitAsync(ct);
        try
        {
            if (_disposed)
            {
                return;
            }

            ClearStateLocked();
        }
        finally
        {
            _keyLock.Release();
        }
    }

    /// <summary>
    /// Clears in-memory cached key material so subsequent operations reload from the database
    /// without blocking the calling thread if an async operation currently holds the key lock.
    /// </summary>
    public void ClearCache()
    {
        if (_disposed)
        {
            return;
        }

        _cacheInvalidated = true;
        _initialized = false;

        if (!_keyLock.Wait(0))
        {
            return;
        }

        try
        {
            if (_disposed)
            {
                return;
            }

            ClearStateLocked();
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private void ClearStateLocked()
    {
        ClearKeyParametersCacheLocked();
        _currentKeyId = null;
        _currentKeyIdLoadedAt = default;
        _initialized = false;
        _cacheInvalidated = false;
    }

    private void ConsumePendingCacheInvalidationLocked()
    {
        if (_cacheInvalidated)
        {
            ClearStateLocked();
        }
    }

    /// <summary>
    /// Asynchronously clears cached key material and disposes synchronization primitives.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _keyLock.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            ClearStateLocked();
            _disposed = true;
        }
        finally
        {
            _keyLock.Release();
        }

        _keyLock.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Synchronously clears cached key material and disposes synchronization primitives using a bounded wait.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cacheInvalidated = true;

        if (!_keyLock.Wait(TimeSpan.FromSeconds(2)))
        {
            GC.SuppressFinalize(this);
            return;
        }

        try
        {
            ClearStateLocked();
        }
        finally
        {
            _keyLock.Release();
        }

        _keyLock.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Signs data using the specified key ID with a short-lived ECDsa instance so rotation cannot race with signing.
    /// </summary>
    public async Task<byte[]> SignDataAsync(string keyId, byte[] data, CancellationToken ct = default)
    {
        var parameters = await GetKeyParametersAsync(keyId, ct);
        try
        {
            using var key = ECDsa.Create(parameters);
            return key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        finally
        {
            ZeroKeyParameters(parameters);
        }
    }

    /// <inheritdoc />
    public async Task<ECDsa> GetEcdsaPrivateKeyAsync(string keyId, CancellationToken ct = default)
    {
        var parameters = await GetKeyParametersAsync(keyId, ct);
        try
        {
            // Return an independent ECDsa instance so key rotation never disposes a caller-held key.
            return ECDsa.Create(parameters);
        }
        finally
        {
            ZeroKeyParameters(parameters);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JsonWebKey>> GetPublicKeysAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureInitializedAsync(ct);

        var now = DateTimeOffset.UtcNow;

        // Get all keys from database (small number expected) and filter in memory
        // Note: DateTimeOffset comparisons don't translate well in SQLite provider
        using var scope = efCoreScopeProvider.CreateScope();
        var allKeys = await scope.ExecuteWithContextAsync(async db =>
            await db.SigningKeys
                .AsNoTracking()
                .ToListAsync(ct));
        scope.Complete();

        var signingKeys = allKeys
            .Where(k => k.ExpiredAt == null || k.ExpiredAt > now)
            .ToList();

        return signingKeys
            .Select(k => new JsonWebKey
            {
                Kty = "EC",
                Kid = k.KeyId,
                Crv = k.CurveName,
                X = k.PublicKeyX,
                Y = k.PublicKeyY,
                Use = "sig",
                Alg = k.Algorithm
            })
            .ToList();
    }

    /// <inheritdoc />
    public async Task<string> GetCurrentKeyIdAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureInitializedAsync(ct);

        await _keyLock.WaitAsync(ct);
        try
        {
            ConsumePendingCacheInvalidationLocked();
            var now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(_currentKeyId) && now - _currentKeyIdLoadedAt < CurrentKeyCacheTtl)
            {
                return _currentKeyId;
            }

            // Refresh active key ID from database to stay synchronized across load-balanced nodes
            using var scope = efCoreScopeProvider.CreateScope();
            var activeKeys = await scope.ExecuteWithContextAsync(async db =>
                await db.SigningKeys
                    .AsNoTracking()
                    .Where(k => k.IsActive)
                    .ToListAsync(ct));
            scope.Complete();

            var latestActive = activeKeys
                .OrderByDescending(k => k.CreatedAt)
                .FirstOrDefault();

            if (latestActive != null)
            {
                if (!string.Equals(_currentKeyId, latestActive.KeyId, StringComparison.Ordinal))
                {
                    ClearKeyParametersCacheLocked();
                }

                _currentKeyId = latestActive.KeyId;
                _currentKeyIdLoadedAt = now;
            }

            return _currentKeyId!;
        }
        finally
        {
            _keyLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task RotateKeysAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureInitializedAsync(ct);

        var gracePeriod = RotationGracePeriod;
        var now = DateTimeOffset.UtcNow;
        var newKeyId = GenerateKeyId();
        var (privateKey, publicKeyX, publicKeyY) = GenerateKeyMaterial();
        var storedPrivateKeyPem = ProtectPrivateKeyPem(privateKey);

        await _keyLock.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                // Mark ALL currently active keys as expiring (prevents lingering extra active keys)
                var activeKeys = await db.SigningKeys
                    .Where(k => k.IsActive)
                    .ToListAsync(ct);

                foreach (var activeKey in activeKeys)
                {
                    activeKey.IsActive = false;
                    activeKey.ExpiredAt = now.Add(gracePeriod);
                }

                // Generate new key
                var newSigningKey = new SigningKey
                {
                    KeyId = newKeyId,
                    IsActive = true,
                    CreatedAt = now,
                    ExpiredAt = null,
                    PrivateKeyPem = storedPrivateKeyPem,
                    PublicKeyX = publicKeyX,
                    PublicKeyY = publicKeyY
                };

                db.SigningKeys.Add(newSigningKey);
                await db.SaveChangesAsync(ct);

                // Clean up old expired keys from database
                // Note: DateTimeOffset comparisons don't translate well in SQLite provider
                var allKeysForCleanup = await db.SigningKeys.ToListAsync(ct);
                var expiredKeys = allKeysForCleanup
                    .Where(k => k.ExpiredAt != null && k.ExpiredAt < now)
                    .ToList();

                if (expiredKeys.Count > 0)
                {
                    db.SigningKeys.RemoveRange(expiredKeys);
                    await db.SaveChangesAsync(ct);
                }

                logger.LogInformation(
                    "Rotated signing keys. New key: {NewKeyId}, Deactivated: {DeactivatedCount}, Expired cleaned: {ExpiredCount}",
                    newKeyId,
                    activeKeys.Count,
                    expiredKeys.Count);
                return true;
            });
            scope.Complete();

            _currentKeyId = newKeyId;
            _currentKeyIdLoadedAt = now;
            ClearKeyParametersCacheLocked();
        }
        finally
        {
            _keyLock.Release();
        }

        // Invalidate cached manifests that include signing keys
        await cacheService.RemoveByTagAsync("protocols", ct);
    }

    /// <inheritdoc />
    public async Task<bool> RotateKeysIfDueAsync(int rotationDays, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (rotationDays <= 0)
        {
            logger.LogDebug(
                "Signing key auto-rotation disabled because configured rotation days is {RotationDays}",
                rotationDays);
            return false;
        }

        await EnsureInitializedAsync(ct);

        List<SigningKey> activeKeys;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            activeKeys = await scope.ExecuteWithContextAsync(async db =>
                await db.SigningKeys
                    .AsNoTracking()
                    .Where(k => k.IsActive)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var activeKey = activeKeys
            .OrderByDescending(k => k.CreatedAt)
            .FirstOrDefault();

        if (activeKey == null)
        {
            logger.LogWarning("No active signing key found when checking rotation policy; rotating now.");
            await RotateKeysAsync(ct);
            return true;
        }

        var dueAt = activeKey.CreatedAt.AddDays(rotationDays);
        if (DateTimeOffset.UtcNow < dueAt)
        {
            return false;
        }

        logger.LogInformation(
            "Signing key {KeyId} reached rotation threshold ({RotationDays} days); rotating.",
            activeKey.KeyId,
            rotationDays);

        await RotateKeysAsync(ct);
        return true;
    }

    private async Task<ECParameters> GetKeyParametersAsync(string keyId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureInitializedAsync(ct);

        await _keyLock.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ConsumePendingCacheInvalidationLocked();

            if (_keyParametersCache.TryGetValue(keyId, out var cachedEntry))
            {
                if (cachedEntry.ExpiredAt.HasValue && cachedEntry.ExpiredAt.Value < DateTimeOffset.UtcNow)
                {
                    ZeroKeyParameters(cachedEntry.Parameters);
                    _keyParametersCache.Remove(keyId);
                    throw new InvalidOperationException($"Signing key '{keyId}' has expired");
                }

                return CloneParameters(cachedEntry.Parameters);
            }

            using var scope = efCoreScopeProvider.CreateScope();
            var signingKey = await scope.ExecuteWithContextAsync(async db =>
                await db.SigningKeys
                    .AsNoTracking()
                    .FirstOrDefaultAsync(k => k.KeyId == keyId, ct));
            scope.Complete();

            if (signingKey == null)
            {
                throw new KeyNotFoundException($"Signing key '{keyId}' not found");
            }

            if (signingKey.ExpiredAt.HasValue && signingKey.ExpiredAt.Value < DateTimeOffset.UtcNow)
            {
                throw new InvalidOperationException($"Signing key '{keyId}' has expired");
            }

            var plaintextPem = UnprotectPrivateKeyPem(signingKey.PrivateKeyPem);
            using var importedKey = ImportPrivateKey(plaintextPem);
            var parameters = importedKey.ExportParameters(includePrivateParameters: true);

            _keyParametersCache[keyId] = new CachedKeyEntry(parameters, signingKey.ExpiredAt);
            return CloneParameters(parameters);
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (_initialized && !_cacheInvalidated)
        {
            return;
        }

        await _keyLock.WaitAsync(ct);
        try
        {
            ConsumePendingCacheInvalidationLocked();
            if (_initialized)
            {
                return;
            }

            // Check if there's an active key in the database
            List<SigningKey> activeKeys;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                activeKeys = await readScope.ExecuteWithContextAsync(async db =>
                    await db.SigningKeys
                        .AsNoTracking()
                        .Where(k => k.IsActive)
                        .ToListAsync(ct));
                readScope.Complete();
            }

            var activeKey = activeKeys
                .OrderByDescending(k => k.CreatedAt)
                .FirstOrDefault();

            if (activeKey != null)
            {
                _currentKeyId = activeKey.KeyId;
                _currentKeyIdLoadedAt = DateTimeOffset.UtcNow;
                logger.LogInformation("SigningKeyStore loaded active key {KeyId} from database", _currentKeyId);
            }
            else
            {
                // No active key exists, create initial key
                var keyId = GenerateKeyId();
                var (privateKey, publicKeyX, publicKeyY) = GenerateKeyMaterial();
                var storedPrivateKeyPem = ProtectPrivateKeyPem(privateKey);

                var signingKey = new SigningKey
                {
                    KeyId = keyId,
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    PrivateKeyPem = storedPrivateKeyPem,
                    PublicKeyX = publicKeyX,
                    PublicKeyY = publicKeyY
                };

                try
                {
                    using (var writeScope = efCoreScopeProvider.CreateScope())
                    {
                        await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            db.SigningKeys.Add(signingKey);
                            await db.SaveChangesAsync(ct);
                            return true;
                        });
                        writeScope.Complete();
                    }

                    _currentKeyId = keyId;
                    _currentKeyIdLoadedAt = DateTimeOffset.UtcNow;
                    logger.LogInformation("SigningKeyStore created initial key {KeyId}", keyId);
                }
                catch (DbUpdateException ex)
                {
                    logger.LogWarning(ex, "Concurrent signing key initialization detected; loading existing active key.");
                    List<SigningKey> existingKeys;
                    using (var retryScope = efCoreScopeProvider.CreateScope())
                    {
                        existingKeys = await retryScope.ExecuteWithContextAsync(async db =>
                            await db.SigningKeys
                                .AsNoTracking()
                                .Where(k => k.IsActive)
                                .ToListAsync(ct));
                        retryScope.Complete();
                    }

                    var existingActive = existingKeys
                        .OrderByDescending(k => k.CreatedAt)
                        .FirstOrDefault();

                    if (existingActive == null)
                    {
                        throw;
                    }

                    _currentKeyId = existingActive.KeyId;
                    _currentKeyIdLoadedAt = DateTimeOffset.UtcNow;
                }
            }

            _initialized = true;
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private string ProtectPrivateKeyPem(string plaintextPem)
    {
        if (providerSettingsProtector == null || providerSettingsProtector.IsProtected(plaintextPem))
        {
            return plaintextPem;
        }

        return providerSettingsProtector.Protect(plaintextPem);
    }

    private string UnprotectPrivateKeyPem(string storedPrivateKeyPem)
    {
        if (providerSettingsProtector != null && providerSettingsProtector.IsProtected(storedPrivateKeyPem))
        {
            return providerSettingsProtector.Unprotect(storedPrivateKeyPem);
        }

        return storedPrivateKeyPem;
    }

    private void ClearKeyParametersCacheLocked()
    {
        foreach (var entry in _keyParametersCache.Values)
        {
            ZeroKeyParameters(entry.Parameters);
        }

        _keyParametersCache.Clear();
    }

    private static ECParameters CloneParameters(ECParameters source)
    {
        return new ECParameters
        {
            Curve = source.Curve,
            D = source.D != null ? (byte[])source.D.Clone() : null,
            Q = new ECPoint
            {
                X = source.Q.X != null ? (byte[])source.Q.X.Clone() : null,
                Y = source.Q.Y != null ? (byte[])source.Q.Y.Clone() : null
            }
        };
    }

    private static void ZeroKeyParameters(ECParameters parameters)
    {
        if (parameters.D != null)
        {
            CryptographicOperations.ZeroMemory(parameters.D);
        }
    }

    private static (string PrivateKeyPem, string PublicKeyX, string PublicKeyY) GenerateKeyMaterial()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = key.ExportPkcs8PrivateKeyPem();
        var parameters = key.ExportParameters(includePrivateParameters: false);

        return (
            privateKeyPem,
            Base64UrlEncoder.Encode(parameters.Q.X!),
            Base64UrlEncoder.Encode(parameters.Q.Y!)
        );
    }

    private static ECDsa ImportPrivateKey(string privateKeyPem)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(privateKeyPem);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static string GenerateKeyId()
    {
        var date = DateTime.UtcNow.ToString("yyyy-MM");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return $"key-{date}-{suffix}";
    }
}
