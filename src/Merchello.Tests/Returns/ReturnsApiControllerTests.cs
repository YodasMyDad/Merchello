using System.Net;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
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
}
