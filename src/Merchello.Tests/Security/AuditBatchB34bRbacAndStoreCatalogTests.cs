using System.Reflection;
using Merchello.Authorization;
using Merchello.Controllers;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB34bRbacAndStoreCatalogTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IMerchelloMultiStoreService _multiStoreService;

    public AuditBatchB34bRbacAndStoreCatalogTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
    }

    [Fact]
    public void S13_06_CustomerSegmentsGetSegments_AllowsCatalogReadForMarketsScreen()
    {
        var method = typeof(CustomerSegmentsApiController).GetMethod(nameof(CustomerSegmentsApiController.GetSegments));
        method.ShouldNotBeNull();

        var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
        authorize.ShouldNotBeNull();
        authorize.Policy.ShouldBe(MerchelloAuthorizationPolicies.CustomersReadOrDiscountsWriteOrCatalogRead);

        var options = new AuthorizationOptions();
        MerchelloAuthorizationPolicies.Register(options);

        var policy = options.GetPolicy(MerchelloAuthorizationPolicies.CustomersReadOrDiscountsWriteOrCatalogRead);
        policy.ShouldNotBeNull();

        var requirement = policy.Requirements.OfType<MerchelloPermissionRequirement>().Single();
        requirement.RequireAll.ShouldBeFalse();
        requirement.RequiredPermissions.ShouldContain(MerchelloPermissions.Catalog.Read);
        requirement.RequiredPermissions.ShouldContain(MerchelloPermissions.Customers.Read);
        requirement.RequiredPermissions.ShouldContain(MerchelloPermissions.Discounts.Write);
    }

    [Fact]
    public async Task S13_06_StoresApiController_GetStore_ReturnsAssignedProductsMetadataWithoutCatalogRead()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var productType = dataBuilder.CreateProductType("Footwear");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var root = dataBuilder.CreateProductRoot("Trail Runner", taxGroup, productType);
        var product = dataBuilder.CreateProduct("Trail Runner - Size 10", root, 120m);
        product.Sku = "TR-10";
        product.Default = true;
        await dataBuilder.SaveChangesAsync();

        var storeResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Store",
            StoreKey = "eu-store",
            StoreCurrencyCode = "EUR"
        });
        storeResult.Success.ShouldBeTrue();
        var store = storeResult.ResultObject!;

        var assignResult = await _multiStoreService.SetStoreProductsAsync(
            store.Id,
            restrictCatalogToAssignedProducts: true,
            productRootIds: [root.Id]);
        assignResult.Success.ShouldBeTrue();

        var userMock = new Mock<IUser>();
        var securityMock = new Mock<IBackOfficeSecurity>();
        securityMock.Setup(s => s.CurrentUser).Returns(userMock.Object);
        var accessorMock = new Mock<IBackOfficeSecurityAccessor>();
        accessorMock.Setup(a => a.BackOfficeSecurity).Returns(securityMock.Object);

        var permissionEvaluatorMock = new Mock<IMerchelloPermissionEvaluator>();
        permissionEvaluatorMock
            .Setup(e => e.HasStoreAccess(userMock.Object, It.IsAny<MerchelloStore>()))
            .Returns(true);

        var controller = new StoresApiController(
            _multiStoreService,
            permissionEvaluatorMock.Object,
            accessorMock.Object,
            _fixture.GetService<ICurrencyService>());

        var actionResult = await controller.GetStore(store.Id);
        var ok = actionResult.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<StoreDetailDto>();

        dto.AssignedProductRootIds.ShouldContain(root.Id);
        var assignedProduct = dto.AssignedProducts.ShouldHaveSingleItem();
        assignedProduct.ProductRootId.ShouldBe(root.Id);
        assignedProduct.Name.ShouldBe("Trail Runner");
        assignedProduct.Sku.ShouldBe("TR-10");
        assignedProduct.ProductTypeName.ShouldBe("Footwear");
    }
}
