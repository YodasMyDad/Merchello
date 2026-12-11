using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using uSync.BackOffice;
using uSync.BackOffice.Configuration;
using uSync.BackOffice.SyncHandlers.Models;

namespace Merchello.Site.Shared.Services;

/// <summary>
/// Registers the Merchello Starter Site with Merchello's setup wizard and Getting Started checklist,
/// enabling automatic detection and one-click uSync storefront import plus immediate starter media sync.
/// </summary>
public class StarterSiteSetupContributor(
    IContentService contentService,
    IUmbracoContextFactory umbracoContextFactory,
    IWebHostEnvironment webHostEnvironment,
    ISyncConfigService syncConfigService,
    ISyncService syncService,
    StarterProductMediaSyncService mediaSyncService,
    ILogger<StarterSiteSetupContributor> logger) : IStarterSiteSetupContributor
{
    private const string StarterKitKey = "merchello-starter-site";
    private const string StarterKitDisplayName = "Merchello Starter Storefront";
    private static readonly Guid RootContentKey = new("7c681bab-458a-4a66-a36c-52af5ad31fae");
    private static readonly Guid HomeContentKey = new("4ce4ef95-4e75-4acc-ac34-fcaaa24e5af3");

    public Task<StarterKitSetupStatusDto?> GetStatusAsync(CancellationToken ct = default)
    {
        var isInstalled = IsStarterContentInstalled();
        var hasUSyncFiles = HasStarterUSyncFiles();

        if (!isInstalled && !hasUSyncFiles)
        {
            return Task.FromResult<StarterKitSetupStatusDto?>(null);
        }

        var status = new StarterKitSetupStatusDto
        {
            Key = StarterKitKey,
            DisplayName = StarterKitDisplayName,
            Description = "Imports the starter document types, templates, media, homepage, basket, and 6 category pages via uSync so your storefront is immediately live.",
            IsInstalled = isInstalled,
            CanInstallAutomatically = hasUSyncFiles,
            RecommendsSampleData = true,
            StorefrontUrl = "/",
            ManualInstructions = "Open the uSync dashboard and run Import to load the starter pages, document types, and templates."
        };

        return Task.FromResult<StarterKitSetupStatusDto?>(status);
    }

    public async Task<InstallStarterKitResultDto> InstallAsync(CancellationToken ct = default)
    {
        if (IsStarterContentInstalled())
        {
            await TrySyncMediaSafelyAsync(ct);

            return new InstallStarterKitResultDto
            {
                Success = true,
                AlreadyInstalled = true,
                Message = $"{StarterKitDisplayName} is already installed.",
                StorefrontUrl = "/"
            };
        }

        if (!HasStarterUSyncFiles())
        {
            return new InstallStarterKitResultDto
            {
                Success = false,
                Message = "Starter uSync files were not found in this project. Run Import from the uSync dashboard manually if you moved your uSync folder."
            };
        }

        var folders = syncConfigService.GetFolders();
        var handlerOptions = new SyncHandlerOptions(
            syncConfigService.Settings.DefaultSet,
            HandlerActions.Import);

        List<uSyncAction> actions;
        using (umbracoContextFactory.EnsureUmbracoContext())
        {
            var results = await syncService.StartupImportAsync(
                folders,
                force: true,
                handlerOptions,
                callbacks: null);
            actions = results?.ToList() ?? [];
        }

        await TrySyncMediaSafelyAsync(ct);

        var failedActions = actions.Where(a => !a.Success).ToList();
        var importedCount = actions.Count(a => a.Success && a.Change != uSync.Core.ChangeType.NoChange);
        var installedNow = IsStarterContentInstalled();

        if (!installedNow)
        {
            var firstFailure = failedActions.Count > 0 ? failedActions[0].Message : null;
            logger.LogWarning(
                "Starter storefront uSync import completed ({Total} actions, {Failed} failed) but Home node was not found. First error: {Error}",
                actions.Count,
                failedActions.Count,
                firstFailure ?? "none");

            return new InstallStarterKitResultDto
            {
                Success = false,
                ItemsImported = importedCount,
                Message = string.IsNullOrWhiteSpace(firstFailure)
                    ? "Starter storefront import did not publish the starter Home page. Open the uSync dashboard to inspect and run Import."
                    : $"Starter storefront import failed: {firstFailure}"
            };
        }

        string? warning = null;
        if (failedActions.Count > 0)
        {
            logger.LogWarning(
                "Starter storefront imported with {FailedCount} non-blocking uSync warnings. First warning: {Message}",
                failedActions.Count,
                failedActions[0].Message);

            warning = $"Starter storefront is live, though {failedActions.Count} uSync item(s) reported warnings. Check the uSync dashboard for details.";
        }

        logger.LogInformation(
            "Starter storefront installed via setup wizard ({Imported} uSync items applied).",
            importedCount);

        return new InstallStarterKitResultDto
        {
            Success = true,
            ItemsImported = importedCount,
            Message = $"{StarterKitDisplayName} has been imported and published.",
            Warning = warning,
            StorefrontUrl = "/"
        };
    }

    private bool IsStarterContentInstalled()
    {
        var home = contentService.GetById(HomeContentKey);
        if (home != null && !home.Trashed)
        {
            return true;
        }

        var root = contentService.GetById(RootContentKey);
        if (root != null && !root.Trashed)
        {
            return contentService.HasChildren(root.Id);
        }

        return false;
    }

    private bool HasStarterUSyncFiles()
    {
        var folders = syncConfigService.GetFolders();
        if (folders == null || folders.Length == 0)
        {
            return false;
        }

        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            var resolvedFolder = Path.IsPathRooted(folder)
                ? folder
                : Path.Combine(
                    webHostEnvironment.ContentRootPath,
                    folder.TrimStart('~', '/', '\\').Replace('/', Path.DirectorySeparatorChar));

            var homeConfigPath = Path.Combine(resolvedFolder, "Content", "home.config");
            if (File.Exists(homeConfigPath))
            {
                return true;
            }
        }

        return false;
    }

    private async Task TrySyncMediaSafelyAsync(CancellationToken ct)
    {
        try
        {
            await mediaSyncService.TryAttachStarterMediaAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Immediate starter product media sync failed; the background service will retry.");
        }
    }
}
