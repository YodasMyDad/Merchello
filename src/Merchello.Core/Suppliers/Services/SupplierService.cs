using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.SupplierNotifications;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Suppliers.Factories;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Suppliers.Services;

public class SupplierService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    SupplierFactory supplierFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<SupplierService> logger,
    IProviderSettingsProtector? providerSettingsProtector = null) : ISupplierService
{
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();

    /// <summary>
    /// Gets all suppliers
    /// </summary>
    public async Task<List<Supplier>> GetSuppliersAsync(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var suppliers = await db.Suppliers
                .AsNoTracking()
                .Include(s => s.Warehouses)
                .Include(s => s.DefaultFulfilmentProviderConfiguration)
                .OrderBy(s => s.Name)
                .ToListAsync(cancellationToken);
            foreach (var supplier in suppliers)
            {
                await UseSharedProviderAsync(db, supplier, cancellationToken);
            }

            return suppliers;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a supplier by ID
    /// </summary>
    public async Task<Supplier?> GetSupplierByIdAsync(Guid supplierId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var supplier = await db.Suppliers
                .AsNoTracking()
                .Include(s => s.Warehouses)
                .Include(s => s.DefaultFulfilmentProviderConfiguration)
                .FirstOrDefaultAsync(s => s.Id == supplierId, cancellationToken);
            if (supplier != null)
            {
                await UseSharedProviderAsync(db, supplier, cancellationToken);
            }

            return supplier;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Creates a new supplier
    /// </summary>
    public async Task<CrudResult<Supplier>> CreateSupplierAsync(
        CreateSupplierParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Supplier>();

        var supplier = supplierFactory.Create(parameters.Name, parameters.Address);
        supplier.Code = parameters.Code;
        supplier.ContactName = parameters.ContactName;
        supplier.ContactEmail = parameters.ContactEmail;
        supplier.ContactPhone = parameters.ContactPhone;
        supplier.ExtendedData = parameters.ExtendedData != null
            ? new Dictionary<string, object>(parameters.ExtendedData)
            : [];
        supplier.DefaultFulfilmentProviderConfigurationId = parameters.DefaultFulfilmentProviderConfigurationId;

        ProtectSensitiveExtendedData(supplier.ExtendedData);

        // Publish "Before" notification - handlers can modify or cancel
        var creatingNotification = new SupplierCreatingNotification(supplier);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = creatingNotification.CancelReason ?? "Supplier creation cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Re-protect in case notification handlers modified supplier extended data
        ProtectSensitiveExtendedData(supplier.ExtendedData);

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                supplier.DefaultFulfilmentProviderConfigurationId = await FulfilmentProviderLink.GetSharedIdAsync(
                    db, supplier.DefaultFulfilmentProviderConfigurationId, cancellationToken);
                db.Suppliers.Add(supplier);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                return result.Success;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        result.ResultObject = supplier;

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new SupplierCreatedNotification(supplier), cancellationToken);

        logger.LogInformation("Created supplier {SupplierId} ({SupplierName})", supplier.Id, supplier.Name);

        return result;
    }

    /// <summary>
    /// Updates an existing supplier
    /// </summary>
    public async Task<CrudResult<Supplier>> UpdateSupplierAsync(
        UpdateSupplierParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Supplier>();

        // First fetch the supplier
        Supplier? supplier;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            supplier = await readScope.ExecuteWithContextAsync(async db =>
                await db.Suppliers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == parameters.SupplierId, cancellationToken));
            readScope.Complete();
        }

        if (supplier == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Supplier not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Apply mutations BEFORE publishing "Before" notification so handlers inspect updated state
        if (parameters.Name != null)
            supplier.Name = parameters.Name;

        if (parameters.Code != null)
            supplier.Code = NullIfWhiteSpace(parameters.Code);

        if (parameters.Address != null)
            supplier.Address = parameters.Address;

        if (parameters.ContactName != null)
            supplier.ContactName = NullIfWhiteSpace(parameters.ContactName);

        if (parameters.ContactEmail != null)
            supplier.ContactEmail = NullIfWhiteSpace(parameters.ContactEmail);

        if (parameters.ContactPhone != null)
            supplier.ContactPhone = NullIfWhiteSpace(parameters.ContactPhone);

        if (parameters.ExtendedData != null)
            supplier.ExtendedData = new Dictionary<string, object>(parameters.ExtendedData);

        if (parameters.ShouldClearDefaultFulfilmentProviderId)
            supplier.DefaultFulfilmentProviderConfigurationId = null;
        else if (parameters.DefaultFulfilmentProviderConfigurationId.HasValue)
            supplier.DefaultFulfilmentProviderConfigurationId = parameters.DefaultFulfilmentProviderConfigurationId;

        supplier.DateUpdated = DateTime.UtcNow;
        ProtectSensitiveExtendedData(supplier.ExtendedData);

        // Publish "Before" notification - handlers can modify or cancel
        var savingNotification = new SupplierSavingNotification(supplier);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = savingNotification.CancelReason ?? "Supplier update cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Re-protect in case notification handlers modified supplier extended data
        ProtectSensitiveExtendedData(supplier.ExtendedData);

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var toUpdate = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == parameters.SupplierId, cancellationToken);
                if (toUpdate == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Supplier not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                toUpdate.Name = supplier.Name;
                toUpdate.Code = supplier.Code;
                toUpdate.Address = supplier.Address;
                toUpdate.ContactName = supplier.ContactName;
                toUpdate.ContactEmail = supplier.ContactEmail;
                toUpdate.ContactPhone = supplier.ContactPhone;
                toUpdate.ExtendedData = supplier.ExtendedData;
                toUpdate.DefaultFulfilmentProviderConfigurationId = await FulfilmentProviderLink.GetSharedIdAsync(
                    db, supplier.DefaultFulfilmentProviderConfigurationId, cancellationToken);
                toUpdate.DateUpdated = supplier.DateUpdated;

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = toUpdate;
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        // Publish "After" notification
        if (result.ResultObject != null)
        {
            await notificationPublisher.PublishAsync(new SupplierSavedNotification(result.ResultObject), cancellationToken);
        }

        return result;
    }

    /// <summary>A field that was cleared in the Backoffice arrives as an empty text and is stored as "no value".</summary>
    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// Deletes a supplier
    /// </summary>
    public async Task<CrudResult<bool>> DeleteSupplierAsync(
        Guid supplierId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        // First fetch the supplier to validate and publish notification
        Supplier? supplierToDelete;
        int warehouseCount;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            supplierToDelete = await readScope.ExecuteWithContextAsync(async db =>
                await db.Suppliers
                    .AsNoTracking()
                    .Include(s => s.Warehouses)
                    .FirstOrDefaultAsync(s => s.Id == supplierId, cancellationToken));
            readScope.Complete();
        }

        if (supplierToDelete == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Supplier not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        warehouseCount = supplierToDelete.Warehouses.Count;

        // Check for warehouse dependencies
        if (warehouseCount > 0 && !force)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Supplier has {warehouseCount} warehouse(s). Use force=true to delete anyway (warehouses will be unlinked, not deleted).",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Publish "Before" notification - handlers can cancel
        var deletingNotification = new SupplierDeletingNotification(supplierToDelete);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = deletingNotification.CancelReason ?? "Supplier deletion cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var supplier = await db.Suppliers
                    .Include(s => s.Warehouses)
                    .FirstOrDefaultAsync(s => s.Id == supplierId, cancellationToken);

                if (supplier == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Supplier not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                // Force delete - unlink warehouses (set SupplierId to null)
                if (supplier.Warehouses.Any())
                {
                    foreach (var warehouse in supplier.Warehouses)
                    {
                        warehouse.SupplierId = null;
                    }

                    logger.LogWarning(
                        "Force deleting supplier {SupplierId} - unlinked {Count} warehouse(s)",
                        supplierId,
                        supplier.Warehouses.Count);
                }

                db.Suppliers.Remove(supplier);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = true;

                logger.LogInformation("Deleted supplier {SupplierId} ({SupplierName})", supplierId, supplier.Name);
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        // Publish "After" notification
        if (result.ResultObject)
        {
            await notificationPublisher.PublishAsync(new SupplierDeletedNotification(supplierToDelete), cancellationToken);
        }

        return result;
    }

    // A supplier saved by an older version can name the provider through the row of one store.
    private static async Task UseSharedProviderAsync(MerchelloDbContext db, Supplier supplier, CancellationToken ct)
    {
        supplier.DefaultFulfilmentProviderConfiguration = await FulfilmentProviderLink.GetSharedAsync(
            db, supplier.DefaultFulfilmentProviderConfiguration, ct);
        supplier.DefaultFulfilmentProviderConfigurationId = supplier.DefaultFulfilmentProviderConfiguration?.Id;
    }

    private void ProtectSensitiveExtendedData(Dictionary<string, object>? extendedData)
    {
        if (extendedData == null || extendedData.Count == 0)
        {
            return;
        }

        if (extendedData.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var rawProfile))
        {
            var profileJson = rawProfile?.UnwrapJsonElement()?.ToString();
            var profile = SupplierDirectProfile.FromJson(profileJson);
            if (profile?.FtpSettings?.Password is { Length: > 0 } password &&
                !_settingsProtector.IsProtected(password))
            {
                var protectedProfile = profile with
                {
                    FtpSettings = profile.FtpSettings with
                    {
                        Password = _settingsProtector.Protect(password)
                    }
                };
                extendedData[SupplierDirectExtendedDataKeys.Profile] = protectedProfile.ToJson();
            }
        }

        if (extendedData.TryGetValue(SupplierDirectExtendedDataKeys.FtpPassword, out var rawPassword))
        {
            var password = rawPassword?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(password) && !_settingsProtector.IsProtected(password))
            {
                extendedData[SupplierDirectExtendedDataKeys.FtpPassword] = _settingsProtector.Protect(password);
            }
        }
    }
}
