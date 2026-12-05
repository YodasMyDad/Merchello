using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Merchello.Core.Shared.Reflection;

namespace Merchello.Core.HealthChecks.Services;

public class HealthCheckService(ExtensionManager extensionManager, IServiceProvider serviceProvider) : IHealthCheckService, IDisposable
{
    private const int MaxPageSize = 200;

    private readonly object _lock = new();
    private List<IHealthCheck>? _cachedChecks;
    private bool _disposed;

    public Task<IReadOnlyList<HealthCheckMetadata>> GetAvailableChecksAsync(CancellationToken ct = default)
    {
        var checks = ResolveChecks();

        IReadOnlyList<HealthCheckMetadata> result = checks
            .Select(c => c.Metadata)
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.Name)
            .ToList();

        return Task.FromResult(result);
    }

    public async Task<HealthCheckResult> RunCheckAsync(string alias, CancellationToken ct = default)
    {
        var check = ResolveCheck(alias);
        return await check.ExecuteAsync(ct);
    }

    public async Task<HealthCheckDetailPage> GetCheckDetailAsync(string alias, int page, int pageSize, CancellationToken ct = default)
    {
        var normalizedPage = Math.Max(1, page);
        var normalizedPageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var check = ResolveCheck(alias);
        return await check.GetDetailPageAsync(normalizedPage, normalizedPageSize, ct);
    }

    public void Dispose()
    {
        List<IHealthCheck>? checksToDispose;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            checksToDispose = _cachedChecks;
            _cachedChecks = null;
        }

        if (checksToDispose != null)
        {
            foreach (var check in checksToDispose)
            {
                if (check is IDisposable disposable)
                {
                    try
                    {
                        disposable.Dispose();
                    }
                    catch
                    {
                        // Ignore disposal errors
                    }
                }
            }
        }

        GC.SuppressFinalize(this);
    }

    private IHealthCheck ResolveCheck(string alias)
    {
        var check = ResolveChecks().FirstOrDefault(c =>
            string.Equals(c.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

        if (check is null)
        {
            throw new InvalidOperationException($"Health check '{alias}' not found.");
        }

        return check;
    }

    private List<IHealthCheck> ResolveChecks()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_cachedChecks != null)
            {
                return _cachedChecks;
            }

            _cachedChecks = extensionManager.GetInstances<IHealthCheck>(
                    predicate: null,
                    useCaching: true,
                    serviceProvider: serviceProvider)
                .Where(c => c is not null)
                .Cast<IHealthCheck>()
                .ToList();

            return _cachedChecks;
        }
    }
}
