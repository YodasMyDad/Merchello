using System.Net;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Returns;

[Collection("Integration Tests")]
public class ReturnsApiControllerTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnsApiControllerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task ReturnsApiController_ProcessRefund_EnforcesRefundCapAndReturns403ProblemDetails()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var customer = builder.CreateCustomer("cap-test@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 250m, customer: customer);
        invoice.SubTotal = 250m;
        invoice.Tax = 0m;
        invoice.Total = 250m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, name: "High-Value Jacket", quantity: 1, amount: 250m, isTaxable: false, taxRate: 0m);
        var payment = builder.CreatePayment(invoice, amount: 250m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var returnService = _fixture.GetService<IReturnService>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var reason = (await returnService.CreateReturnReasonAsync(new CreateReturnReasonParameters
        {
            Name = "Damaged",
            IsActive = true
        })).ResultObject!;

        var created = (await returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters
                {
                    OriginalLineItemId = lineItem.Id,
                    QuantityRequested = 1,
                    ReturnReasonId = reason.Id
                }
            ]
        })).ResultObject!;

        await returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = created.Id,
            AutoRestock = false,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = created.LineItems!.First().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.Damaged,
                    ShouldRestock = false
                }
            ]
        });

        var mockUser = new Mock<IUser>();
        var mockPermService = new Mock<IMerchelloCurrentUserPermissionService>();
        mockPermService.Setup(s => s.GetCurrentUser()).Returns(mockUser.Object);

        var mockRefundAuth = new Mock<IRefundAuthorizationService>();
        mockRefundAuth
            .Setup(s => s.AuthorizeInvoiceSettlementAsync(It.IsAny<AuthorizeInvoiceSettlementParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = "Refund of £250.00 exceeds your group cap of £100.00."
            });

        var controller = new ReturnsApiController(
            returnService,
            currencyService,
            refundAuthorizationService: mockRefundAuth.Object,
            currentUserPermissionService: mockPermService.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var response = await controller.ProcessRefund(created.Id, new ProcessReturnRefundDto
        {
            PaymentId = payment.Id,
            IsManualRefund = true
        });

        var objResult = response.ShouldBeOfType<ObjectResult>();
        objResult.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        var problem = objResult.Value.ShouldBeOfType<ProblemDetails>();
        problem.Detail!.ShouldContain("exceeds your group cap");
    }

    [Fact]
    public async Task PreviewRefund_ShowsTheManualPart_AndProcessRefundKeepsItOpenUntilItIsConfirmed()
    {
        _fixture.ResetMocks();
        FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), ("purchase-order", 30m)]);
        var users = new Mock<IMerchelloCurrentUserPermissionService>();
        users.Setup(s => s.GetCurrentUser()).Returns(RefundLimitedUser.Create("cap:100|invoice"));
        var controller = new ReturnsApiController(
            scenario.Returns,
            _fixture.GetService<ICurrencyService>(),
            refundAuthorizationService: _fixture.GetService<IRefundAuthorizationService>(),
            currentUserPermissionService: users.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await controller.PreviewRefund(Guid.NewGuid())).ShouldBeOfType<NotFoundObjectResult>();
        var preview = Answer<ReturnRefundPreviewDto>(await controller.PreviewRefund(scenario.ReturnId));
        var open = Answer<ReturnDetailDto>(await controller.ProcessRefund(scenario.ReturnId));
        var settled = Answer<ReturnDetailDto>(await controller.ProcessRefund(scenario.ReturnId, new ProcessReturnRefundDto { ManualAmountPaid = preview.ManualAmount }));

        preview.ManualAmount.ShouldBe(30m);
        open.Status.ShouldBe(ReturnStatus.Processing);
        open.ManualAmountDue.ShouldBe(30m);
        open.Warnings.Single().ShouldContain("30");
        settled.Status.ShouldBe(ReturnStatus.Completed);
        settled.Warnings.ShouldBeEmpty();

        static T Answer<T>(IActionResult response) where T : class =>
            response.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<T>();
    }

    /// <summary>
    /// "The refund was not made" makes money refundable again, so it needs what the same answer on the order needs.
    /// </summary>
    [Theory]
    [InlineData(false, false, StatusCodes.Status401Unauthorized)]
    [InlineData(true, false, StatusCodes.Status403Forbidden)]
    [InlineData(true, true, StatusCodes.Status200OK)]
    public async Task CancelReturn_WithARefundThatWasNotMade_NeedsAUserWhoMayRefund(bool isSignedIn, bool mayRefund, int expected)
    {
        _fixture.ResetMocks();
        FakeRefundGateway.Register(_fixture, "card").Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();
        var users = new Mock<IMerchelloCurrentUserPermissionService>();
        users.Setup(s => s.GetCurrentUser()).Returns(isSignedIn ? RefundLimitedUser.Create("cap:100|invoice") : null);
        users.Setup(s => s.HasPermission(MerchelloPermissions.Payments.Refund)).Returns(mayRefund);
        var controller = new ReturnsApiController(
            scenario.Returns,
            _fixture.GetService<ICurrencyService>(),
            refundAuthorizationService: _fixture.GetService<IRefundAuthorizationService>(),
            currentUserPermissionService: users.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var response = await controller.CancelReturn(scenario.ReturnId, new CancelReturnDto { Reason = "Mistake", RefundsNotMade = [1] });

        response.ShouldBeAssignableTo<ObjectResult>()!.StatusCode.ShouldBe(expected);
        (await scenario.LoadAsync()).Status.ShouldBe(mayRefund ? ReturnStatus.Cancelled : ReturnStatus.Processing);
    }

    [Fact]
    public async Task ProcessRefund_WhenOnlyPartIsRefunded_Answers400AndCountsOnlyTheRestNextTime()
    {
        _fixture.ResetMocks();
        FakeRefundGateway.Register(_fixture, "good");
        FakeRefundGateway.Register(_fixture, "bad").Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("good", 60m), ("bad", 40m)]);
        var users = new Mock<IMerchelloCurrentUserPermissionService>();
        users.Setup(s => s.GetCurrentUser()).Returns(RefundLimitedUser.Create("cap:100|invoice"));
        var controller = new ReturnsApiController(
            scenario.Returns,
            _fixture.GetService<ICurrencyService>(),
            refundAuthorizationService: _fixture.GetService<IRefundAuthorizationService>(),
            currentUserPermissionService: users.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await controller.ProcessRefund(scenario.ReturnId)).ShouldBeOfType<BadRequestObjectResult>().Value!.ToString()!.ShouldContain("60");
        var detail = (await controller.ProcessRefund(scenario.ReturnId)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ReturnDetailDto>();

        detail.RefundAmount.ShouldBe(100m);
        detail.Refunds.Count.ShouldBe(2);
        detail.OpenRefundAmount.ShouldBe(0m);
    }

    [Fact]
    public async Task CustomerAccountApiController_ReturnEndpoints_EnforceAuthCsrfIdorAndHideStaffNotes()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var aliceMemberKey = Guid.NewGuid();
        var bobMemberKey = Guid.NewGuid();
        var alice = builder.CreateCustomer("alice-rma@example.com", "Alice", "Rma");
        alice.MemberKey = aliceMemberKey;
        var bob = builder.CreateCustomer("bob-rma@example.com", "Bob", "Rma");
        bob.MemberKey = bobMemberKey;

        var aliceInvoice = builder.CreateInvoice(alice.Email, total: 80m, customer: alice);
        aliceInvoice.SubTotal = 80m;
        aliceInvoice.Tax = 0m;
        aliceInvoice.Total = 80m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var aliceOrder = builder.CreateOrder(aliceInvoice, warehouse, shippingOption, OrderStatus.Completed);
        var aliceItem = builder.CreateLineItem(aliceOrder, name: "Canvas Bag", quantity: 1, amount: 80m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(aliceInvoice, amount: 80m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var returnService = _fixture.GetService<IReturnService>();
        var customerService = _fixture.GetService<ICustomerService>();
        var accountService = _fixture.GetService<ICustomerAccountService>();
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var currencyService = _fixture.GetService<ICurrencyService>();

        var reason = (await returnService.CreateReturnReasonAsync(new CreateReturnReasonParameters
        {
            Name = "Changed mind",
            IsActive = true
        })).ResultObject!;

        CustomerAccountApiController CreateController(Guid? memberKey, bool includeCsrf = true)
        {
            var memberManager = new Mock<IMemberManager>();
            memberManager
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(memberKey.HasValue
                    ? new MemberIdentityUser(1) { Key = memberKey.Value, Email = "member@example.com", UserName = "member@example.com" }
                    : null);

            var controller = new CustomerAccountApiController(
                memberManager.Object,
                customerService,
                accountService,
                addressService,
                storeContext: storeContext,
                returnService: returnService,
                currencyService: currencyService);

            var httpContext = new DefaultHttpContext();
            httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.88");
            if (includeCsrf)
            {
                httpContext.Request.Headers["X-Requested-With"] = "fetch";
            }
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

        // 1. Unauthenticated -> 401
        (await CreateController(null).GetReturns()).ShouldBeOfType<UnauthorizedObjectResult>();

        // 2. Missing CSRF header on POST -> 403
        var noCsrfResult = await CreateController(aliceMemberKey, includeCsrf: false).CreateReturnRequest(
            aliceInvoice.Id,
            new CreateReturnRequestDto
            {
                ReturnType = ReturnType.Refund,
                LineItems =
                [
                    new CreateReturnLineItemDto
                    {
                        OriginalLineItemId = aliceItem.Id,
                        QuantityRequested = 1,
                        ReturnReasonId = reason.Id
                    }
                ]
            });
        noCsrfResult.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 3. Cross-customer IDOR: Bob checking Alice's order eligibility -> 404
        (await CreateController(bobMemberKey).GetOrderReturnEligibility(aliceInvoice.Id)).ShouldBeOfType<NotFoundResult>();

        // 4. Alice creates return with valid CSRF -> 201 and DTO has no StaffNotes property
        var createRes = await CreateController(aliceMemberKey).CreateReturnRequest(
            aliceInvoice.Id,
            new CreateReturnRequestDto
            {
                ReturnType = ReturnType.Refund,
                CustomerNotes = "Wrong colour",
                StaffNotes = "Injected staff note must be ignored",
                LineItems =
                [
                    new CreateReturnLineItemDto
                    {
                        OriginalLineItemId = aliceItem.Id,
                        QuantityRequested = 1,
                        ReturnReasonId = reason.Id
                    }
                ]
            });
        var createdObj = createRes.ShouldBeOfType<CreatedAtActionResult>();
        var dto = createdObj.Value.ShouldBeOfType<CustomerReturnDto>();
        dto.RmaNumber.ShouldStartWith("RMA-");
        dto.CanCancel.ShouldBeTrue();
        typeof(CustomerReturnDto).GetProperty("StaffNotes").ShouldBeNull();

        // 5. Cross-customer IDOR: Bob cannot view, submit tracking, or cancel Alice's return -> 404
        (await CreateController(bobMemberKey).GetReturn(dto.Id)).ShouldBeOfType<NotFoundResult>();
        (await CreateController(bobMemberKey).SubmitReturnTracking(dto.Id, new MarkReturnInTransitDto { TrackingNumber = "HACK" }))
            .ShouldBeOfType<NotFoundResult>();
        (await CreateController(bobMemberKey).CancelReturn(dto.Id, new CancelReturnDto { Reason = "Hack" }))
            .ShouldBeOfType<NotFoundResult>();

        // 6. Alice cancels her own return -> 200
        var cancelRes = await CreateController(aliceMemberKey).CancelReturn(dto.Id, new CancelReturnDto { Reason = "Decided to keep" });
        var cancelledDto = cancelRes.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<CustomerReturnDto>();
        cancelledDto.Status.ShouldBe(ReturnStatus.Cancelled);
    }

    [Fact]
    public async Task ReturnsApiController_ReceiveReturn_PropagatesWarningsToDetailDto()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var product = builder.CreateProduct("Unmapped Jacket", price: 60m);
        // Deliberately do NOT create a ProductWarehouse row so AutoRestock emits a warning
        var customer = builder.CreateCustomer("warn@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 60m, customer: customer);
        invoice.SubTotal = 60m;
        invoice.Tax = 0m;
        invoice.Total = 60m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        order.ShippedDate = DateTime.UtcNow.AddDays(-2);
        var lineItem = builder.CreateLineItem(order, product: product, name: "Unmapped Jacket", quantity: 1, amount: 60m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invoice, amount: 60m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var returnService = _fixture.GetService<IReturnService>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var reason = (await returnService.CreateReturnReasonAsync(new CreateReturnReasonParameters
        {
            Name = "Too big",
            IsActive = true
        })).ResultObject!;

        var created = (await returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters
                {
                    OriginalLineItemId = lineItem.Id,
                    QuantityRequested = 1,
                    ReturnReasonId = reason.Id
                }
            ]
        })).ResultObject!;

        var controller = new ReturnsApiController(returnService, currencyService);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var response = await controller.ReceiveReturn(created.Id, new ReceiveReturnDto
        {
            AutoRestock = true,
            LineItems =
            [
                new ReceiveReturnLineItemDto
                {
                    ReturnLineItemId = created.LineItems!.Single().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.New,
                    ShouldRestock = true
                }
            ]
        });

        var okResult = response.ShouldBeOfType<OkObjectResult>();
        var detail = okResult.Value.ShouldBeOfType<ReturnDetailDto>();
        detail.Warnings.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task CustomerAccountApiController_GetReturns_SetsPaginationHeaders_ReturnAddress_AndRestockingFee()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var memberKey = Guid.NewGuid();
        var customer = builder.CreateCustomer("portal-rma@example.com", "Clara", "Portal");
        customer.MemberKey = memberKey;

        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.Total = 100m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        order.ShippedDate = DateTime.UtcNow.AddDays(-2);
        var line1 = builder.CreateLineItem(order, name: "Item One", quantity: 1, amount: 50m, isTaxable: false, taxRate: 0m);
        var line2 = builder.CreateLineItem(order, name: "Item Two", quantity: 1, amount: 50m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invoice, amount: 100m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var returnService = _fixture.GetService<IReturnService>();
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync();
        var origReturnAddr = runtimeSettings.Returns.ReturnAddressOverride;
        runtimeSettings.Returns.ReturnAddressOverride = "Merchello Returns Dock\nUnit 4, Logistics Way\nLondon SW1A 1AA";

        try
        {
            var reason = (await returnService.CreateReturnReasonAsync(new CreateReturnReasonParameters
            {
                Name = "Wrong size",
                IsActive = true
            })).ResultObject!;

            // Return 1: Approved (should surface ReturnAddress)
            var r1 = (await returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = invoice.Id,
                ReturnType = ReturnType.StoreCredit,
                AutoApprove = true,
                LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = line1.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
            })).ResultObject!;

            // Return 2: Completed with £5 restocking fee
            var r2 = (await returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = invoice.Id,
                ReturnType = ReturnType.StoreCredit,
                AutoApprove = true,
                LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = line2.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
            })).ResultObject!;
            (await returnService.ReceiveReturnAsync(new ReceiveReturnParameters
            {
                ReturnId = r2.Id,
                LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = r2.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = false }]
            })).Success.ShouldBeTrue();
            (await returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
            {
                ReturnId = r2.Id,
                ReturnTypeOverride = ReturnType.StoreCredit,
                RestockingFee = 5m
            })).Success.ShouldBeTrue();

            var memberManager = new Mock<IMemberManager>();
            memberManager
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = customer.Email, UserName = customer.Email });

            var controller = new CustomerAccountApiController(
                memberManager.Object,
                _fixture.GetService<ICustomerService>(),
                _fixture.GetService<ICustomerAccountService>(),
                _fixture.GetService<ICustomerAddressService>(),
                storeContext: _fixture.GetService<IStoreContext>(),
                storeSettingsService: storeSettingsService,
                returnService: returnService,
                currencyService: _fixture.GetService<ICurrencyService>());
            var httpContext = new DefaultHttpContext();
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

            // Page 1 with pageSize=1 sets X-Total-Count=2 and X-Has-More=true
            var page1Res = await controller.GetReturns(page: 1, pageSize: 1);
            var page1List = page1Res.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<List<CustomerReturnDto>>();
            page1List.Count.ShouldBe(1);
            httpContext.Response.Headers["X-Total-Count"].ToString().ShouldBe("2");
            httpContext.Response.Headers["X-Has-More"].ToString().ShouldBe("true");

            // Full list returns both with ReturnAddress on Approved return and FormattedRestockingFee on Completed return
            var allRes = await controller.GetReturns(page: 1, pageSize: 20);
            var allList = allRes.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<List<CustomerReturnDto>>();
            allList.Count.ShouldBe(2);
            var approvedDto = allList.Single(x => x.Id == r1.Id);
            approvedDto.ReturnAddress.ShouldNotBeNullOrWhiteSpace();
            approvedDto.ReturnAddress!.ShouldContain("Merchello Returns Dock");

            var completedDto = allList.Single(x => x.Id == r2.Id);
            completedDto.RestockingFee.ShouldBe(5m);
            completedDto.FormattedRestockingFee.ShouldContain("5.00");
            completedDto.ReturnAddress.ShouldBeNull();
        }
        finally
        {
            runtimeSettings.Returns.ReturnAddressOverride = origReturnAddr;
        }
    }
}
