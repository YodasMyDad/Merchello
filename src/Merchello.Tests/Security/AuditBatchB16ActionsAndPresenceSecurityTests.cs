using System.Security.Claims;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Actions.Dtos;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Presence;
using Merchello.Presence.Models;
using Merchello.Presence.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;
using ActionContext = Merchello.Core.Actions.Models.ActionContext;
using MerchelloActionResult = Merchello.Core.Actions.Models.ActionResult;

namespace Merchello.Tests.Security;

public class AuditBatchB16ActionsAndPresenceSecurityTests
{
    [Fact]
    public async Task S07_05_ActionsApiController_MapsInvoiceAndProductRootCategoriesToOrdersAndCatalogPermissions()
    {
        var invoiceDownload = CreateMockAction("inv.download", ActionCategory.Invoice, ActionBehavior.Download);
        var invoiceServer = CreateMockAction("inv.exec", ActionCategory.Invoice, ActionBehavior.ServerSide);
        var rootDownload = CreateMockAction("root.download", ActionCategory.ProductRoot, ActionBehavior.Download);
        var rootServer = CreateMockAction("root.exec", ActionCategory.ProductRoot, ActionBehavior.ServerSide);

        var resolver = new Mock<IActionResolver>();
        resolver.Setup(r => r.GetActions()).Returns([invoiceDownload.Object, invoiceServer.Object, rootDownload.Object, rootServer.Object]);
        resolver.Setup(r => r.GetAction("inv.download")).Returns(invoiceDownload.Object);
        resolver.Setup(r => r.GetAction("inv.exec")).Returns(invoiceServer.Object);
        resolver.Setup(r => r.GetAction("root.download")).Returns(rootDownload.Object);
        resolver.Setup(r => r.GetAction("root.exec")).Returns(rootServer.Object);

        // Settings.Write-only user MUST be denied Invoice and ProductRoot actions
        var settingsOnlyPerms = new Mock<IMerchelloCurrentUserPermissionService>();
        settingsOnlyPerms.Setup(p => p.HasPermission(MerchelloPermissions.Settings.Write)).Returns(true);
        var settingsController = new ActionsApiController(resolver.Object, settingsOnlyPerms.Object);

        var settingsList = settingsController.GetActions().ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<List<ActionDto>>();
        settingsList.ShouldBeEmpty();
        (await settingsController.ExecuteAction(new ExecuteActionDto { ActionKey = "inv.exec" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await settingsController.DownloadAction(new ExecuteActionDto { ActionKey = "inv.download" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await settingsController.ExecuteAction(new ExecuteActionDto { ActionKey = "root.exec" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await settingsController.DownloadAction(new ExecuteActionDto { ActionKey = "root.download" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();

        // Orders.Read user can download Invoice actions, cannot execute server-side Invoice write actions
        var ordersReadPerms = new Mock<IMerchelloCurrentUserPermissionService>();
        ordersReadPerms.Setup(p => p.HasPermission(MerchelloPermissions.Orders.Read)).Returns(true);
        var ordersReadController = new ActionsApiController(resolver.Object, ordersReadPerms.Object);
        (await ordersReadController.DownloadAction(new ExecuteActionDto { ActionKey = "inv.download" }, CancellationToken.None)).ShouldBeOfType<FileContentResult>();
        (await ordersReadController.ExecuteAction(new ExecuteActionDto { ActionKey = "inv.exec" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();

        // Catalog.Write user can execute ProductRoot server-side actions
        var catalogWritePerms = new Mock<IMerchelloCurrentUserPermissionService>();
        catalogWritePerms.Setup(p => p.HasPermission(MerchelloPermissions.Catalog.Write)).Returns(true);
        var catalogWriteController = new ActionsApiController(resolver.Object, catalogWritePerms.Object);
        (await catalogWriteController.ExecuteAction(new ExecuteActionDto { ActionKey = "root.exec" }, CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task S14_01_ActionsApiController_And_DataSyncApiController_FailClosedWhenPermissionServiceIsNull()
    {
        var serverAction = CreateMockAction("order.exec", ActionCategory.Order, ActionBehavior.ServerSide);
        var downloadAction = CreateMockAction("order.download", ActionCategory.Order, ActionBehavior.Download);
        var resolver = new Mock<IActionResolver>();
        resolver.Setup(r => r.GetActions()).Returns([serverAction.Object, downloadAction.Object]);
        resolver.Setup(r => r.GetAction("order.exec")).Returns(serverAction.Object);
        resolver.Setup(r => r.GetAction("order.download")).Returns(downloadAction.Object);

        var actionsController = new ActionsApiController(resolver.Object, currentUserPermissionService: null);
        var listed = actionsController.GetActions().ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<List<ActionDto>>();
        listed.ShouldBeEmpty();
        (await actionsController.ExecuteAction(new ExecuteActionDto { ActionKey = "order.exec" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await actionsController.DownloadAction(new ExecuteActionDto { ActionKey = "order.download" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();

        var dataSyncController = new DataSyncApiController(
            Mock.Of<IDataSyncService>(),
            Mock.Of<IBackOfficeSecurityAccessor>(),
            currentUserPermissionService: null);

        (await dataSyncController.GetOverview(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await dataSyncController.StartExport(new StartDataSyncExportDto { EntityType = DataSyncEntityType.Orders }, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();
    }

    [Fact]
    public async Task S14_01_ActionsApiController_EnforcesStoreScopeAcrossProductRootProductWarehouseAndSupplier()
    {
        var storeAId = Guid.NewGuid();
        var allowedRootId = Guid.NewGuid();
        var otherRootId = Guid.NewGuid();
        var otherVariantId = Guid.NewGuid();
        var allowedWarehouseId = Guid.NewGuid();
        var otherWarehouseId = Guid.NewGuid();
        var otherSupplierId = Guid.NewGuid();

        var storeContext = new StoreContext();
        storeContext.SetStore(storeAId, "store-a", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: false);

        var perms = new Mock<IMerchelloCurrentUserPermissionService>();
        perms.Setup(p => p.HasPermission(It.IsAny<string>())).Returns(true);

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore.Setup(m => m.GetAllowedProductRootIdsAsync(storeAId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { allowedRootId });
        multiStore.Setup(m => m.GetAllowedWarehouseIdsAsync(storeAId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { allowedWarehouseId });

        var productService = new Mock<IProductService>();
        productService.Setup(p => p.GetVariantLookupsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new VariantLookupDto { Id = otherVariantId, Found = true, ProductRootId = otherRootId }]);

        var supplierService = new Mock<ISupplierService>();
        supplierService.Setup(s => s.GetSupplierByIdAsync(otherSupplierId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Supplier
            {
                Id = otherSupplierId,
                Name = "Store B Supplier",
                Warehouses = [new Warehouse { Id = otherWarehouseId, Name = "Store B WH" }]
            });

        var execAction = CreateMockAction("test.exec", ActionCategory.ProductRoot, ActionBehavior.ServerSide);
        var resolver = new Mock<IActionResolver>();
        resolver.Setup(r => r.GetAction("test.exec")).Returns(execAction.Object);

        var controller = new ActionsApiController(
            resolver.Object,
            currentUserPermissionService: perms.Object,
            invoiceService: Mock.Of<IInvoiceService>(),
            storeContext: storeContext,
            multiStoreService: multiStore.Object,
            productService: productService.Object,
            supplierService: supplierService.Object);

        // Disallowed entities MUST return 404 without executing the action
        (await controller.ExecuteAction(new ExecuteActionDto { ActionKey = "test.exec", ProductRootId = otherRootId }, CancellationToken.None))
            .ShouldBeOfType<NotFoundObjectResult>();
        (await controller.ExecuteAction(new ExecuteActionDto { ActionKey = "test.exec", ProductId = otherVariantId }, CancellationToken.None))
            .ShouldBeOfType<NotFoundObjectResult>();
        (await controller.ExecuteAction(new ExecuteActionDto { ActionKey = "test.exec", WarehouseId = otherWarehouseId }, CancellationToken.None))
            .ShouldBeOfType<NotFoundObjectResult>();
        (await controller.ExecuteAction(new ExecuteActionDto { ActionKey = "test.exec", SupplierId = otherSupplierId }, CancellationToken.None))
            .ShouldBeOfType<NotFoundObjectResult>();
        execAction.Verify(a => a.ExecuteAsync(It.IsAny<ActionContext>(), It.IsAny<CancellationToken>()), Times.Never);

        // Allowed entity succeeds
        (await controller.ExecuteAction(new ExecuteActionDto { ActionKey = "test.exec", ProductRootId = allowedRootId, WarehouseId = allowedWarehouseId }, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();
        execAction.Verify(a => a.ExecuteAsync(It.IsAny<ActionContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task S02_10_MerchelloPresenceHub_JoinEntity_RejectsMissingPermissionAndCrossStoreInvoice()
    {
        var userKey = Guid.NewGuid();
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var invoiceAId = Guid.NewGuid();
        var invoiceBId = Guid.NewGuid();
        var storeA = new MerchelloStore { Id = storeAId, StoreKey = "store-a", DisplayName = "Store A", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = storeBId, StoreKey = "store-b", DisplayName = "Store B", IsDefault = false, IsActive = true };

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(userKey);
        userMock.SetupGet(u => u.Name).Returns("Store A Operator");
        userMock.SetupGet(u => u.Avatar).Returns((string?)null);

        var userService = new Mock<IUserService>();
        userService.Setup(s => s.GetAsync(userKey)).ReturnsAsync(userMock.Object);

        var invoiceService = new Mock<IInvoiceService>();
        invoiceService.Setup(s => s.GetInvoiceAsync(invoiceAId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = invoiceAId, StoreId = storeAId });
        invoiceService.Setup(s => s.GetInvoiceAsync(invoiceBId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = invoiceBId, StoreId = storeBId });

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore.Setup(s => s.GetAllStoresAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([storeA, storeB]);

        var evaluator = new Mock<IMerchelloPermissionEvaluator>();
        evaluator.Setup(e => e.IsAdministrator(userMock.Object)).Returns(false);
        evaluator.Setup(e => e.HasPermission(userMock.Object, MerchelloPermissions.Orders.Read)).Returns(true);
        evaluator.Setup(e => e.HasPermission(userMock.Object, MerchelloPermissions.Catalog.Read)).Returns(false);
        evaluator.Setup(e => e.FilterAccessibleStores(userMock.Object, It.IsAny<IEnumerable<MerchelloStore>>()))
            .Returns([storeA]);
        evaluator.Setup(e => e.HasStoreAccess(userMock.Object, storeA)).Returns(true);
        evaluator.Setup(e => e.HasStoreAccess(userMock.Object, storeB)).Returns(false);

        var presenceTracking = new Mock<IPresenceTrackingService>();
        presenceTracking.Setup(p => p.Join(It.IsAny<string>(), It.IsAny<EntityPresenceRecord>(), true)).Returns(true);
        presenceTracking.Setup(p => p.GetPresence(It.IsAny<string>())).Returns([]);

        var groups = new Mock<IGroupManager>();
        var clientProxy = new Mock<IClientProxy>();
        var clients = new Mock<IHubCallerClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(clientProxy.Object);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(Constants.Security.OpenIdDictSubClaimType, userKey.ToString())],
            "test"));
        var hubContext = new Mock<HubCallerContext>();
        hubContext.SetupGet(c => c.ConnectionId).Returns("conn-1");
        hubContext.SetupGet(c => c.User).Returns(principal);
        hubContext.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);

        var hub = new MerchelloPresenceHub(
            presenceTracking.Object,
            userService.Object,
            authorizationHelper: null,
            permissionEvaluator: evaluator.Object,
            invoiceService: invoiceService.Object,
            productService: null,
            multiStoreService: multiStore.Object)
        {
            Context = hubContext.Object,
            Groups = groups.Object,
            Clients = clients.Object
        };

        // 1. Missing Catalog.Read permission -> rejected
        await hub.JoinEntity($"product:{Guid.NewGuid()}");
        // 2. Unknown entity prefix -> rejected
        await hub.JoinEntity($"unknown:{Guid.NewGuid()}");
        // 3. Cross-store Store B invoice -> rejected
        await hub.JoinEntity($"invoice:{invoiceBId}");

        groups.Verify(g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        presenceTracking.Verify(p => p.Join(It.IsAny<string>(), It.IsAny<EntityPresenceRecord>(), true), Times.Never);

        // 4. Same-store Store A invoice with Orders.Read -> allowed
        var allowedKey = $"invoice:{invoiceAId}";
        await hub.JoinEntity(allowedKey);
        groups.Verify(g => g.AddToGroupAsync("conn-1", allowedKey, It.IsAny<CancellationToken>()), Times.Once);
        presenceTracking.Verify(p => p.Join(allowedKey, It.IsAny<EntityPresenceRecord>(), true), Times.Once);
    }

    [Fact]
    public async Task MerchelloPresenceHub_JoinEntity_SucceedsForUmbraco19CookiePrincipalWithIntegerNameIdentifierAndSubGuid()
    {
        var userKey = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(userKey);
        userMock.SetupGet(u => u.Name).Returns("Cookie Auth User");
        userMock.SetupGet(u => u.Avatar).Returns((string?)null);

        var userService = new Mock<IUserService>();
        userService.Setup(u => u.GetAsync(userKey)).ReturnsAsync(userMock.Object);

        var evaluator = new Mock<IMerchelloPermissionEvaluator>();
        evaluator.Setup(e => e.IsAdministrator(userMock.Object)).Returns(true);
        evaluator.Setup(e => e.HasPermission(userMock.Object, MerchelloPermissions.Orders.Read)).Returns(true);

        var presenceTracking = new Mock<IPresenceTrackingService>();
        presenceTracking.Setup(p => p.Join(It.IsAny<string>(), It.IsAny<EntityPresenceRecord>(), true)).Returns(true);
        presenceTracking.Setup(p => p.GetPresence(It.IsAny<string>())).Returns([]);

        var groups = new Mock<IGroupManager>();
        var clientProxy = new Mock<IClientProxy>();
        var clients = new Mock<IHubCallerClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(clientProxy.Object);

        // Umbraco 19 BackOffice cookie principal carries integer NameIdentifier AND GUID sub claim.
        var cookiePrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "42"),
                new Claim(Constants.Security.OpenIdDictSubClaimType, userKey.ToString())
            ],
            Constants.Security.BackOfficeAuthenticationType));

        var hubContext = new Mock<HubCallerContext>();
        hubContext.SetupGet(c => c.ConnectionId).Returns("conn-cookie-1");
        hubContext.SetupGet(c => c.User).Returns(cookiePrincipal);
        hubContext.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);

        var hub = new MerchelloPresenceHub(
            presenceTracking.Object,
            userService.Object,
            authorizationHelper: null,
            permissionEvaluator: evaluator.Object)
        {
            Context = hubContext.Object,
            Groups = groups.Object,
            Clients = clients.Object
        };

        var entityKey = $"invoice:{invoiceId}";
        await hub.JoinEntity(entityKey);

        groups.Verify(g => g.AddToGroupAsync("conn-cookie-1", entityKey, It.IsAny<CancellationToken>()), Times.Once);
        presenceTracking.Verify(
            p => p.Join(
                entityKey,
                It.Is<EntityPresenceRecord>(r => r.UserKey == userKey && r.DisplayName == "Cookie Auth User"),
                true),
            Times.Once);
    }

    private static Mock<IMerchelloAction> CreateMockAction(string key, ActionCategory category, ActionBehavior behavior)
    {
        var action = new Mock<IMerchelloAction>();
        action.SetupGet(a => a.Metadata).Returns(new ActionMetadata
        {
            Key = key,
            DisplayName = key,
            Category = category,
            Behavior = behavior
        });
        action.Setup(a => a.ExecuteAsync(It.IsAny<ActionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(behavior == ActionBehavior.Download
                ? new MerchelloActionResult { Success = true, FileBytes = "ok"u8.ToArray(), ContentType = "text/csv", FileName = "out.csv" }
                : MerchelloActionResult.Ok("done"));
        return action;
    }
}
