using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment.Integration;

[Collection("Integration Tests")]
public class SupplierDirectSubmissionIntegrationTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly TestDataBuilder _dataBuilder;

    public SupplierDirectSubmissionIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _dataBuilder = _fixture.CreateDataBuilder();
    }

    [Fact]
    public async Task HandleAsync_PaymentCreated_OnPaidSupplierDirect_SubmitsOrder()
    {
        var scenario = await CreateSupplierDirectOrderAsync(
            SupplierDirectSubmissionTrigger.OnPaid,
            providerKey: SupplierDirectProviderDefaults.ProviderKey,
            withSuccessfulPayment: true,
            withExistingShipment: false,
            configureProvider: true);

        var payment = await GetPaymentByInvoiceAsync(scenario.InvoiceId);

        using var scope = _fixture.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<FulfilmentOrderSubmissionHandler>();
        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        var updatedOrder = await _fixture.DbContext.Orders
            .AsNoTracking()
            .FirstAsync(o => o.Id == scenario.OrderId);

        updatedOrder.FulfilmentProviderReference.ShouldNotBeNullOrWhiteSpace();
        updatedOrder.Status.ShouldBe(OrderStatus.Processing);
        scenario.Provider.ShouldNotBeNull();
        scenario.Provider!.SubmittedOrderIds.ShouldContain(scenario.OrderId);
    }

    [Fact]
    public async Task HandleAsync_PaymentCreated_ExplicitReleaseSupplierDirect_DoesNotSubmitOrder()
    {
        var scenario = await CreateSupplierDirectOrderAsync(
            SupplierDirectSubmissionTrigger.ExplicitRelease,
            providerKey: SupplierDirectProviderDefaults.ProviderKey,
            withSuccessfulPayment: true,
            withExistingShipment: false,
            configureProvider: true);

        var payment = await GetPaymentByInvoiceAsync(scenario.InvoiceId);

        using var scope = _fixture.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<FulfilmentOrderSubmissionHandler>();
        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        var updatedOrder = await _fixture.DbContext.Orders
            .AsNoTracking()
            .FirstAsync(o => o.Id == scenario.OrderId);

        updatedOrder.FulfilmentProviderReference.ShouldBeNull();
        scenario.Provider.ShouldNotBeNull();
        scenario.Provider!.SubmittedOrderIds.Count.ShouldBe(0);
    }

    [Fact]
    public async Task HandleAsync_PaymentCreated_NonSupplierDirect_SubmitsOrder()
    {
        var supplier = _dataBuilder.CreateSupplier();
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
        {
            SubmissionTrigger = SupplierDirectSubmissionTrigger.ExplicitRelease,
            DeliveryMethod = SupplierDirectDeliveryMethod.Email
        }.ToJson();

        var providerConfig = _dataBuilder.CreateFulfilmentProviderConfiguration(
            providerKey: "shipbob",
            displayName: "ShipBob");
        var warehouse = _dataBuilder.CreateWarehouse(supplier: supplier);
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, providerConfig);
        var shippingOption = _dataBuilder.CreateShippingOption(warehouse: warehouse);
        var invoice = _dataBuilder.CreateInvoice(total: 40m);
        var order = _dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        _dataBuilder.CreateLineItem(order, name: "ShipBob Product", quantity: 1, amount: 40m, lineItemType: LineItemType.Product);
        _dataBuilder.CreatePayment(invoice, amount: invoice.Total);

        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var provider = new TestFulfilmentProvider();
        var registeredProvider = new RegisteredFulfilmentProvider(provider, providerConfig);
        _fixture.FulfilmentProviderManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(
                It.Is<Guid>(id => id == providerConfig.Id),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        var payment = await GetPaymentByInvoiceAsync(invoice.Id);
        using var scope = _fixture.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<FulfilmentOrderSubmissionHandler>();
        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        var updatedOrder = await _fixture.DbContext.Orders
            .AsNoTracking()
            .FirstAsync(o => o.Id == order.Id);
        updatedOrder.FulfilmentProviderReference.ShouldNotBeNullOrWhiteSpace();
        provider.SubmittedOrders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SubmitOrderAsync_ExplicitRelease_PaidSupplierDirect_SubmitsAndAutoCreatesPreparingShipment()
    {
        var scenario = await CreateSupplierDirectOrderAsync(
            SupplierDirectSubmissionTrigger.ExplicitRelease,
            providerKey: SupplierDirectProviderDefaults.ProviderKey,
            withSuccessfulPayment: true,
            withExistingShipment: false,
            configureProvider: true);

        using var scope = _fixture.CreateScope();
        var submissionService = scope.ServiceProvider.GetRequiredService<IFulfilmentSubmissionService>();

        var result = await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = scenario.OrderId,
            Source = FulfilmentSubmissionSource.ExplicitRelease,
            RequirePaidInvoice = true
        });

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject!.FulfilmentProviderReference.ShouldNotBeNullOrWhiteSpace();

        _fixture.DbContext.ChangeTracker.Clear();
        var shipments = await _fixture.DbContext.Shipments
            .AsNoTracking()
            .Where(s => s.OrderId == scenario.OrderId)
            .ToListAsync();

        shipments.Count.ShouldBe(1);
        shipments[0].Status.ShouldBe(ShipmentStatus.Preparing);
        shipments[0].LineItems.Sum(li => li.Quantity).ShouldBe(2);
        scenario.Provider.ShouldNotBeNull();
        scenario.Provider!.SubmittedOrderIds.ShouldContain(scenario.OrderId);
    }

    [Fact]
    public async Task SubmitOrderAsync_ExplicitRelease_WithExistingShipment_DoesNotCreateDuplicateShipment()
    {
        var scenario = await CreateSupplierDirectOrderAsync(
            SupplierDirectSubmissionTrigger.ExplicitRelease,
            providerKey: SupplierDirectProviderDefaults.ProviderKey,
            withSuccessfulPayment: true,
            withExistingShipment: true,
            configureProvider: true);

        var beforeCount = await _fixture.DbContext.Shipments
            .AsNoTracking()
            .CountAsync(s => s.OrderId == scenario.OrderId);
        beforeCount.ShouldBe(1);

        using var scope = _fixture.CreateScope();
        var submissionService = scope.ServiceProvider.GetRequiredService<IFulfilmentSubmissionService>();

        var result = await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = scenario.OrderId,
            Source = FulfilmentSubmissionSource.ExplicitRelease,
            RequirePaidInvoice = true
        });

        result.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var afterCount = await _fixture.DbContext.Shipments
            .AsNoTracking()
            .CountAsync(s => s.OrderId == scenario.OrderId);

        afterCount.ShouldBe(1);
    }

    [Fact]
    public async Task SubmitOrderAsync_ExplicitRelease_NonSupplierDirect_ReturnsPolicyError()
    {
        var scenario = await CreateSupplierDirectOrderAsync(
            SupplierDirectSubmissionTrigger.ExplicitRelease,
            providerKey: "shipbob",
            withSuccessfulPayment: true,
            withExistingShipment: false,
            configureProvider: false);

        using var scope = _fixture.CreateScope();
        var submissionService = scope.ServiceProvider.GetRequiredService<IFulfilmentSubmissionService>();

        var result = await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = scenario.OrderId,
            Source = FulfilmentSubmissionSource.ExplicitRelease,
            RequirePaidInvoice = true
        });

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m =>
            m.ResultMessageType == ResultMessageType.Error &&
            (m.Message ?? string.Empty).Contains("Supplier Direct", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SubmitOrderAsync_ExplicitRelease_UnpaidSupplierDirect_ReturnsPaidGateError()
    {
        var scenario = await CreateSupplierDirectOrderAsync(
            SupplierDirectSubmissionTrigger.ExplicitRelease,
            providerKey: SupplierDirectProviderDefaults.ProviderKey,
            withSuccessfulPayment: false,
            withExistingShipment: false,
            configureProvider: true);

        using var scope = _fixture.CreateScope();
        var submissionService = scope.ServiceProvider.GetRequiredService<IFulfilmentSubmissionService>();

        var result = await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = scenario.OrderId,
            Source = FulfilmentSubmissionSource.ExplicitRelease,
            RequirePaidInvoice = true
        });

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m =>
            m.ResultMessageType == ResultMessageType.Error &&
            (m.Message ?? string.Empty).Contains("not fully paid", StringComparison.OrdinalIgnoreCase));
        scenario.Provider.ShouldNotBeNull();
        scenario.Provider!.SubmittedOrderIds.Count.ShouldBe(0);
    }

    [Fact]
    public async Task SubmitOrderAsync_RealSupplierDirectEmailWithCsvAndEmptyBody_QueuesAndDeliversExactCsvAttachment()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"merchello_sd_email_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var supplier = _dataBuilder.CreateSupplier(name: "Belts Co");
            supplier.ContactEmail = "fallback@beltsco.test";
            supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
            {
                SubmissionTrigger = SupplierDirectSubmissionTrigger.OnPaid,
                DeliveryMethod = SupplierDirectDeliveryMethod.Email,
                EmailSettings = new EmailDeliverySettings
                {
                    RecipientEmail = "easycsv@beltsco.test",
                    SubjectTemplate = "Belts Order {Date:yyyy-MM-dd}",
                    AttachCsv = true,
                    UseEmptyBody = true
                },
                CsvSettings = new CsvColumnMapping
                {
                    FileNameTemplate = "Belts_{OrderNumber}.csv",
                    QuoteAllFields = true,
                    IncludeUtf8Bom = false,
                    SanitizeFormulas = false,
                    Columns = new Dictionary<string, string>
                    {
                        ["OrderNumber"] = "Order Number",
                        ["Sku"] = "SKU",
                        ["Quantity"] = "Qty",
                        ["RecipientName"] = "Name",
                        ["AddressOne"] = "Address 1",
                        ["AddressTwo"] = "Address 2",
                        ["TownCity"] = "City",
                        ["CountyStateName"] = "County",
                        ["PostalCode"] = "Postcode",
                        ["CountryName"] = "Country",
                        ["Phone"] = "Phone"
                    }
                }
            }.ToJson();

            var providerConfig = _dataBuilder.CreateFulfilmentProviderConfiguration(
                providerKey: SupplierDirectProviderDefaults.ProviderKey,
                displayName: "Supplier Direct");
            var warehouse = _dataBuilder.CreateWarehouse(supplier: supplier);
            _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, providerConfig);

            var shippingOption = _dataBuilder.CreateShippingOption(warehouse: warehouse);
            var shippingAddress = new Address
            {
                Name = "Jane Doe",
                AddressOne = "12 High Street",
                AddressTwo = null,
                TownCity = "Canterbury",
                CountyState = new CountyState { Name = "Kent", RegionCode = null },
                PostalCode = "CT1 2AA",
                CountryCode = "GB",
                Country = "United Kingdom",
                Phone = "+447700900123",
                Email = "jane@customer.test"
            };
            var invoice = _dataBuilder.CreateInvoice(total: 50m);
            invoice.InvoiceNumber = "INV-9001";
            invoice.ShippingAddress = shippingAddress;
            var order = _dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
            order.DateCreated = new DateTime(2026, 12, 21, 14, 0, 0, DateTimeKind.Utc);
            var lineItem = _dataBuilder.CreateLineItem(
                order,
                name: "Classic Belt",
                quantity: 1,
                amount: 50m,
                lineItemType: LineItemType.Product);
            lineItem.Sku = "BELT-32";
            _dataBuilder.CreatePayment(invoice, amount: invoice.Total);

            var emailConfig = new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = "Supplier Fulfilment Order",
                Topic = Constants.EmailTopics.FulfilmentSupplierOrder,
                Enabled = true,
                TemplatePath = "SupplierOrder.cshtml",
                ToExpression = "{{supplierEmail}}",
                ReplyToExpression = "orders@mystore.test",
                SubjectExpression = "New Order #{{orderNumber}}"
            };
            _fixture.DbContext.EmailConfigurations.Add(emailConfig);

            await _dataBuilder.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();

            var hostEnvMock = new Mock<IHostEnvironment>();
            hostEnvMock.SetupGet(x => x.ContentRootPath).Returns(tempRoot);
            var emailOptions = Options.Create(new EmailSettings
            {
                DefaultFromAddress = "noreply@mystore.test",
                AttachmentStoragePath = "attachments"
            });
            var merchelloOptions = Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings { Name = "My Store", Email = "store@mystore.test" }
            });
            var storageService = new EmailAttachmentStorageService(
                hostEnvMock.Object,
                emailOptions,
                NullLogger<EmailAttachmentStorageService>.Instance);

            var emailConfigServiceMock = new Mock<IEmailConfigurationService>();
            emailConfigServiceMock
                .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
                .ReturnsAsync([emailConfig]);

            var tokenResolverMock = new Mock<IEmailTokenResolver>();
            tokenResolverMock
                .Setup(x => x.ResolveTokens<SupplierOrderNotification>(It.IsAny<string>(), It.IsAny<EmailModel<SupplierOrderNotification>>()))
                .Returns((string tpl, EmailModel<SupplierOrderNotification> _) => tpl);

            var templateRendererMock = new Mock<IEmailTemplateRenderer>();
            EmailMessage? sentMessage = null;
            byte[]? sentAttachmentBytes = null;
            string? sentAttachmentFileName = null;
            var emailSenderMock = new Mock<IEmailSender>();
            emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
            emailSenderMock
                .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
                .Callback<EmailMessage, string, bool, TimeSpan?>((msg, _, _, _) =>
                {
                    sentMessage = msg;
                    var att = msg.Attachments?.SingleOrDefault();
                    if (att != null)
                    {
                        sentAttachmentFileName = att.FileName;
                        using var ms = new MemoryStream();
                        att.Stream.CopyTo(ms);
                        sentAttachmentBytes = ms.ToArray();
                    }
                })
                .Returns(Task.CompletedTask);

            var emailService = new EmailService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                emailConfigServiceMock.Object,
                tokenResolverMock.Object,
                new Mock<IEmailAttachmentResolver>().Object,
                storageService,
                templateRendererMock.Object,
                emailSenderMock.Object,
                new Mock<ISampleNotificationFactory>().Object,
                emailOptions,
                merchelloOptions,
                NullLogger<EmailService>.Instance);

            var realProvider = new SupplierDirectFulfilmentProvider(
                emailConfigServiceMock.Object,
                emailService,
                new Mock<IFtpClientFactory>().Object,
                new SupplierDirectCsvGenerator(),
                NullLogger<SupplierDirectFulfilmentProvider>.Instance);
            await realProvider.ConfigureAsync(providerConfig);

            _fixture.FulfilmentProviderManagerMock
                .Setup(x => x.GetConfiguredProviderAsync(
                    It.Is<Guid>(id => id == providerConfig.Id),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegisteredFulfilmentProvider(realProvider, providerConfig));

            var payment = await GetPaymentByInvoiceAsync(invoice.Id);
            using var scope = _fixture.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<FulfilmentOrderSubmissionHandler>();
            await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

            _fixture.DbContext.ChangeTracker.Clear();
            var updatedOrder = await _fixture.DbContext.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
            updatedOrder.FulfilmentProviderReference.ShouldNotBeNullOrWhiteSpace();
            updatedOrder.FulfilmentProviderReference!.ShouldStartWith("email:");

            var deliveryId = Guid.Parse(updatedOrder.FulfilmentProviderReference["email:".Length..]);
            var queuedDelivery = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == deliveryId);
            queuedDelivery.Status.ShouldBe(OutboundDeliveryStatus.Pending);
            queuedDelivery.EmailRecipients.ShouldBe("easycsv@beltsco.test");
            queuedDelivery.EmailSubject.ShouldBe("Belts Order 2026-12-21");
            queuedDelivery.EmailBody.ShouldBe(string.Empty);
            templateRendererMock.Verify(
                x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()),
                Times.Never);

            var delivered = await emailService.DeliverAsync(deliveryId);
            delivered.ShouldBeTrue();

            sentMessage.ShouldNotBeNull();
            sentMessage!.Subject.ShouldBe("Belts Order 2026-12-21");
            sentMessage.IsBodyHtml.ShouldBeFalse();
            sentMessage.Body.ShouldBe(" ");
            sentAttachmentFileName.ShouldBe("Belts_INV-9001.csv");
            sentAttachmentBytes.ShouldNotBeNull();
            (sentAttachmentBytes![0] == 0xEF && sentAttachmentBytes[1] == 0xBB && sentAttachmentBytes[2] == 0xBF).ShouldBeFalse();

            var csvLines = Encoding.UTF8.GetString(sentAttachmentBytes)
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
            csvLines.Length.ShouldBe(2);
            csvLines[0].ShouldBe(
                "\"Order Number\",\"SKU\",\"Qty\",\"Name\",\"Address 1\",\"Address 2\",\"City\",\"County\",\"Postcode\",\"Country\",\"Phone\"");
            csvLines[1].ShouldBe(
                "\"INV-9001\",\"BELT-32\",\"1\",\"Jane Doe\",\"12 High Street\",\"\",\"Canterbury\",\"Kent\",\"CT1 2AA\",\"United Kingdom\",\"+447700900123\"");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SubmitOrderAsync_RealSupplierDirectEmailWithCsv_WhenAttachmentStorageFails_FailsOrderForRetry()
    {
        var supplier = _dataBuilder.CreateSupplier(name: "Belts Co");
        supplier.ContactEmail = "orders@beltsco.test";
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
        {
            SubmissionTrigger = SupplierDirectSubmissionTrigger.OnPaid,
            DeliveryMethod = SupplierDirectDeliveryMethod.Email,
            EmailSettings = new EmailDeliverySettings
            {
                RecipientEmail = "orders@beltsco.test",
                AttachCsv = true,
                UseEmptyBody = true
            }
        }.ToJson();

        var providerConfig = _dataBuilder.CreateFulfilmentProviderConfiguration(
            providerKey: SupplierDirectProviderDefaults.ProviderKey,
            displayName: "Supplier Direct");
        var warehouse = _dataBuilder.CreateWarehouse(supplier: supplier);
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, providerConfig);

        var shippingOption = _dataBuilder.CreateShippingOption(warehouse: warehouse);
        var invoice = _dataBuilder.CreateInvoice(total: 50m);
        invoice.InvoiceNumber = "INV-9002";
        var order = _dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        var lineItem = _dataBuilder.CreateLineItem(order, name: "Classic Belt", quantity: 1, amount: 50m, lineItemType: LineItemType.Product);
        lineItem.Sku = "BELT-32";
        _dataBuilder.CreatePayment(invoice, amount: invoice.Total);

        var emailConfig = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Supplier Fulfilment Order",
            Topic = Constants.EmailTopics.FulfilmentSupplierOrder,
            Enabled = true,
            TemplatePath = "SupplierOrder.cshtml",
            ToExpression = "{{supplierEmail}}",
            SubjectExpression = "New Order #{{orderNumber}}"
        };
        _fixture.DbContext.EmailConfigurations.Add(emailConfig);

        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var failingStorageMock = new Mock<IEmailAttachmentStorageService>();
        failingStorageMock
            .Setup(x => x.SaveAttachmentAsync(It.IsAny<Guid>(), It.IsAny<EmailAttachmentResult>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Simulated disk write failure"));

        var emailConfigServiceMock = new Mock<IEmailConfigurationService>();
        emailConfigServiceMock
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
            .ReturnsAsync([emailConfig]);

        var tokenResolverMock = new Mock<IEmailTokenResolver>();
        tokenResolverMock
            .Setup(x => x.ResolveTokens<SupplierOrderNotification>(It.IsAny<string>(), It.IsAny<EmailModel<SupplierOrderNotification>>()))
            .Returns((string tpl, EmailModel<SupplierOrderNotification> _) => tpl);

        var emailService = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            emailConfigServiceMock.Object,
            tokenResolverMock.Object,
            new Mock<IEmailAttachmentResolver>().Object,
            failingStorageMock.Object,
            new Mock<IEmailTemplateRenderer>().Object,
            new Mock<IEmailSender>().Object,
            new Mock<ISampleNotificationFactory>().Object,
            Options.Create(new EmailSettings { DefaultFromAddress = "noreply@mystore.test" }),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { Name = "My Store", Email = "store@mystore.test" } }),
            NullLogger<EmailService>.Instance);

        var realProvider = new SupplierDirectFulfilmentProvider(
            emailConfigServiceMock.Object,
            emailService,
            new Mock<IFtpClientFactory>().Object,
            new SupplierDirectCsvGenerator(),
            NullLogger<SupplierDirectFulfilmentProvider>.Instance);
        await realProvider.ConfigureAsync(providerConfig);

        _fixture.FulfilmentProviderManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(
                It.Is<Guid>(id => id == providerConfig.Id),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(realProvider, providerConfig));

        var payment = await GetPaymentByInvoiceAsync(invoice.Id);
        using var scope = _fixture.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<FulfilmentOrderSubmissionHandler>();
        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        _fixture.DbContext.ChangeTracker.Clear();
        var updatedOrder = await _fixture.DbContext.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        updatedOrder.FulfilmentProviderReference.ShouldBeNull();
        updatedOrder.FulfilmentRetryCount.ShouldBe(1);
        updatedOrder.FulfilmentErrorMessage.ShouldNotBeNull();
        updatedOrder.FulfilmentErrorMessage.ShouldContain("Simulated disk write failure");

        var deliveries = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().ToListAsync();
        deliveries.Count.ShouldBe(1);
        deliveries[0].Status.ShouldBe(OutboundDeliveryStatus.Failed);
        deliveries[0].ErrorMessage.ShouldNotBeNull();
        deliveries[0].ErrorMessage!.ShouldContain("Simulated disk write failure");
    }

    private async Task<(Guid OrderId, Guid InvoiceId, IntegrationSupplierDirectProvider? Provider)> CreateSupplierDirectOrderAsync(
        SupplierDirectSubmissionTrigger submissionTrigger,
        string providerKey,
        bool withSuccessfulPayment,
        bool withExistingShipment,
        bool configureProvider)
    {
        var supplier = _dataBuilder.CreateSupplier();
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
        {
            SubmissionTrigger = submissionTrigger,
            DeliveryMethod = SupplierDirectDeliveryMethod.Email
        }.ToJson();

        var providerConfig = _dataBuilder.CreateFulfilmentProviderConfiguration(
            providerKey: providerKey,
            displayName: "Integration Provider");
        var warehouse = _dataBuilder.CreateWarehouse(supplier: supplier);
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, providerConfig);

        var shippingOption = _dataBuilder.CreateShippingOption(warehouse: warehouse);
        var invoice = _dataBuilder.CreateInvoice(total: 40m);
        var order = _dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        _dataBuilder.CreateLineItem(
            order,
            name: "Supplier Product",
            quantity: 2,
            amount: 20m,
            lineItemType: LineItemType.Product);

        if (withExistingShipment)
        {
            _dataBuilder.CreateShipment(order, warehouse);
        }

        if (withSuccessfulPayment)
        {
            _dataBuilder.CreatePayment(invoice, amount: invoice.Total);
        }

        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        IntegrationSupplierDirectProvider? provider = null;
        if (configureProvider)
        {
            provider = new IntegrationSupplierDirectProvider();
            ConfigureProvider(providerConfig, provider);
        }

        return (order.Id, invoice.Id, provider);
    }

    private void ConfigureProvider(
        FulfilmentProviderConfiguration providerConfig,
        IntegrationSupplierDirectProvider provider)
    {
        var registeredProvider = new RegisteredFulfilmentProvider(provider, providerConfig);
        _fixture.FulfilmentProviderManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(
                It.Is<Guid>(id => id == providerConfig.Id),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);
    }

    private async Task<Payment> GetPaymentByInvoiceAsync(Guid invoiceId)
    {
        return await _fixture.DbContext.Payments
            .AsNoTracking()
            .FirstAsync(p => p.InvoiceId == invoiceId);
    }
}
