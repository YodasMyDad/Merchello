using System.Text;
using Merchello.Core;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment.Providers.SupplierDirect;

public class SupplierDirectFulfilmentProviderTests
{
    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsNoProviderLevelFields()
    {
        var provider = CreateProvider(
            new Mock<IEmailConfigurationService>().Object,
            new Mock<IEmailService>().Object,
            new Mock<IFtpClientFactory>().Object);

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.ShouldBeEmpty();
    }

    [Fact]
    public async Task SubmitOrderAsync_Email_ReturnsEmailReferenceWithOutboundDeliveryId()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var deliveryId = Guid.NewGuid();

        emailConfigurationService
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new EmailConfiguration
                {
                    Id = Guid.NewGuid(),
                    Name = "Supplier Order",
                    Topic = Constants.EmailTopics.FulfilmentSupplierOrder,
                    Enabled = true,
                    TemplatePath = "SupplierOrder.cshtml",
                    ToExpression = "placeholder@example.com",
                    SubjectExpression = "placeholder"
                }
            ]);

        emailService
            .Setup(x => x.QueueDeliveryAsync(
                It.Is<EmailConfiguration>(c => c.ToExpression == "orders@supplier.test"),
                It.IsAny<SupplierOrderNotification>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery
            {
                Id = deliveryId,
                Status = OutboundDeliveryStatus.Pending
            });

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateEmailProfile("orders@supplier.test").ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        result.ProviderReference.ShouldBe($"email:{deliveryId}");
    }

    [Fact]
    public async Task SubmitOrderAsync_Ftp_UsesTransportAndReturnsFtpReference()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var ftpClient = new Mock<IFtpClient>();

        ftpClientFactory
            .Setup(x => x.CreateClientAsync(
                It.Is<FtpConnectionSettings>(settings =>
                    !settings.UseSftp &&
                    settings.Host == "ftp.supplier.test" &&
                    settings.UseTls &&
                    settings.UsePassiveMode &&
                    settings.TimeoutSeconds == SupplierDirectProviderDefaults.DefaultTimeoutSeconds),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ftpClient.Object);

        ftpClient
            .Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<byte[]>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateFtpProfile().ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        result.ProviderReference.ShouldNotBeNull();
        result.ProviderReference.ShouldStartWith("ftp:/orders/");

        ftpClient.Verify(
            x => x.UploadFileAsync(
                It.Is<string>(path => path.StartsWith("/orders/") && path.EndsWith(".csv")),
                It.Is<byte[]>(content => content.Length > 0),
                false,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SubmitOrderAsync_Ftp_UsesSupplierCsvSettings_WhenConfigured()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var ftpClient = new Mock<IFtpClient>();
        byte[]? uploadedContent = null;

        ftpClientFactory
            .Setup(x => x.CreateClientAsync(It.IsAny<FtpConnectionSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ftpClient.Object);

        ftpClient
            .Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<byte[]>(), false, It.IsAny<CancellationToken>()))
            .Callback<string, byte[], bool, CancellationToken>((_, content, _, _) => uploadedContent = content)
            .ReturnsAsync(true);

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateFtpProfile(
            new CsvColumnMapping
            {
                Columns = new Dictionary<string, string>
                {
                    ["OrderNumber"] = "Order #",
                    ["Sku"] = "Item SKU"
                },
                StaticColumns = new Dictionary<string, string>
                {
                    ["Source"] = "Merchello"
                }
            }).ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        uploadedContent.ShouldNotBeNull();

        var csvText = Encoding.UTF8.GetString(uploadedContent);
        var lines = csvText
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        lines.Count.ShouldBe(2);
        lines[0].TrimStart('\uFEFF').ShouldBe("Order #,Item SKU,Source");
        lines[1].ShouldContain("ORD-1001,SKU-001,Merchello");
    }

    [Fact]
    public async Task SubmitOrderAsync_Ftp_WhenFileAlreadyExists_TreatsAsIdempotentSuccess()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var ftpClient = new Mock<IFtpClient>();

        ftpClientFactory
            .Setup(x => x.CreateClientAsync(It.IsAny<FtpConnectionSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ftpClient.Object);

        ftpClient
            .Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<byte[]>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        ftpClient
            .Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateFtpProfile().ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        result.ProviderReference.ShouldStartWith("ftp:/orders/");
        ftpClient.Verify(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SubmitOrderAsync_Ftp_WhenUploadFailsAndFileMissing_ReturnsFailure()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var ftpClient = new Mock<IFtpClient>();

        ftpClientFactory
            .Setup(x => x.CreateClientAsync(It.IsAny<FtpConnectionSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ftpClient.Object);

        ftpClient
            .Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<byte[]>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        ftpClient
            .Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateFtpProfile().ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Failed to upload supplier order file");
    }

    [Fact]
    public async Task SubmitOrderAsync_UsesSupplierProfileOverride_WhenPresent()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var ftpClient = new Mock<IFtpClient>();

        ftpClientFactory
            .Setup(x => x.CreateClientAsync(
                It.Is<FtpConnectionSettings>(settings => settings.UseSftp && settings.Host == "sftp.supplier.test"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ftpClient.Object);

        ftpClient
            .Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<byte[]>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateSftpProfile().ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        result.ProviderReference.ShouldStartWith("sftp:/sftp-orders/");
    }

    [Fact]
    public async Task TestConnectionAsync_ReturnsSuccessWithoutEmailTopicConfiguration()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();

        emailConfigurationService
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var result = await provider.TestConnectionAsync();

        result.Success.ShouldBeTrue();
        result.AccountName.ShouldNotBeNull();
        result.AccountName.ShouldContain("per-supplier only");
    }

    [Fact]
    public async Task SubmitOrderAsync_Email_ReturnsConfigurationErrorWhenNoRecipientCanBeResolved()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData["SupplierContactEmail"] = string.Empty;
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateEmailProfile(null).ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ErrorClassification.ConfigurationError.ToString());
        emailConfigurationService.Verify(
            x => x.GetEnabledByTopicAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SubmitOrderAsync_ReturnsConfigurationErrorWhenSupplierProfileMissing()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ErrorClassification.ConfigurationError.ToString());
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("missing a Supplier Direct delivery profile");
        emailConfigurationService.Verify(
            x => x.GetEnabledByTopicAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        ftpClientFactory.Verify(
            x => x.CreateClientAsync(It.IsAny<FtpConnectionSettings>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SubmitOrderAsync_Email_WithAttachCsvAndUseEmptyBody_QueuesCsvAttachmentAndResolvedSubject()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var deliveryId = Guid.NewGuid();
        EmailConfiguration? capturedConfig = null;
        QueueEmailDeliveryOptions? capturedOptions = null;

        emailConfigurationService
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new EmailConfiguration
                {
                    Id = Guid.NewGuid(),
                    Name = "Supplier Order",
                    Topic = Constants.EmailTopics.FulfilmentSupplierOrder,
                    Enabled = true,
                    TemplatePath = "SupplierOrder.cshtml",
                    ToExpression = "placeholder@example.com",
                    ReplyToExpression = "ops@store.test",
                    SubjectExpression = "placeholder"
                }
            ]);

        emailService
            .Setup(x => x.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<SupplierOrderNotification>(),
                It.IsAny<QueueEmailDeliveryOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<EmailConfiguration, SupplierOrderNotification, QueueEmailDeliveryOptions, CancellationToken>((cfg, _, opts, _) =>
            {
                capturedConfig = cfg;
                capturedOptions = opts;
            })
            .ReturnsAsync(new OutboundDelivery
            {
                Id = deliveryId,
                Status = OutboundDeliveryStatus.Pending
            });

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest() with
        {
            OrderDateUtc = new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc),
            ShippingAddress = new FulfilmentAddress
            {
                Name = "Alice Smith",
                AddressOne = "10 Downing Street",
                TownCity = "London",
                CountyState = "Greater London",
                CountyStateName = "Greater London",
                PostalCode = "SW1A 2AA",
                CountryCode = "GB",
                CountryName = "United Kingdom",
                Phone = "+447700900123"
            }
        };

        var profile = new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Email,
            EmailSettings = new EmailDeliverySettings
            {
                RecipientEmail = "easycsv@parser.test",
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
                    ["CountryName"] = "Country",
                    ["Phone"] = "Phone"
                }
            }
        };
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = profile.ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        result.ProviderReference.ShouldBe($"email:{deliveryId}");
        result.ExtendedData["FileName"].ShouldBe("Belts_ORD-1001.csv");

        capturedConfig.ShouldNotBeNull();
        capturedConfig!.ToExpression.ShouldBe("easycsv@parser.test");
        capturedConfig.ReplyToExpression.ShouldBe("ops@store.test");
        capturedConfig.SubjectExpression.ShouldBe("Belts Order 2026-12-21");

        capturedOptions.ShouldNotBeNull();
        capturedOptions!.UseEmptyPlainTextBody.ShouldBeTrue();
        capturedOptions.FailOnAttachmentError.ShouldBeTrue();
        capturedOptions.AdditionalAttachments.ShouldNotBeNull();
        capturedOptions.AdditionalAttachments!.Count.ShouldBe(1);

        var attachment = capturedOptions.AdditionalAttachments[0];
        attachment.FileName.ShouldBe("Belts_ORD-1001.csv");
        attachment.ContentType.ShouldBe("text/csv");
        (attachment.Content[0] == 0xEF && attachment.Content[1] == 0xBB && attachment.Content[2] == 0xBF).ShouldBeFalse();
        var lines = Encoding.UTF8.GetString(attachment.Content)
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe("\"Order Number\",\"SKU\",\"Country\",\"Phone\"");
        lines[1].ShouldBe("\"ORD-1001\",\"SKU-001\",\"United Kingdom\",\"+447700900123\"");
    }

    [Fact]
    public async Task SubmitOrderAsync_Email_WhenAttachCsvFailsDuringQueueing_FailsSubmissionForRetry()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();

        emailConfigurationService
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new EmailConfiguration
                {
                    Id = Guid.NewGuid(),
                    Name = "Supplier Order",
                    Topic = Constants.EmailTopics.FulfilmentSupplierOrder,
                    Enabled = true,
                    TemplatePath = "SupplierOrder.cshtml",
                    ToExpression = "placeholder@example.com",
                    SubjectExpression = "placeholder"
                }
            ]);

        emailService
            .Setup(x => x.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<SupplierOrderNotification>(),
                It.IsAny<QueueEmailDeliveryOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                Status = OutboundDeliveryStatus.Failed,
                ErrorMessage = "Attachment error: Disk full"
            });

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Email,
            EmailSettings = new EmailDeliverySettings
            {
                RecipientEmail = "orders@supplier.test",
                AttachCsv = true,
                UseEmptyBody = true
            }
        }.ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Disk full");
    }

    [Fact]
    public async Task SubmitOrderAsync_Email_WithDefaultColumnsAndFormattingOverrides_PreservesCsvOptions()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        QueueEmailDeliveryOptions? capturedOptions = null;

        emailConfigurationService
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new EmailConfiguration
                {
                    Id = Guid.NewGuid(),
                    Name = "Supplier Order",
                    Topic = Constants.EmailTopics.FulfilmentSupplierOrder,
                    Enabled = true,
                    TemplatePath = "SupplierOrder.cshtml",
                    ToExpression = "placeholder@example.com",
                    SubjectExpression = "placeholder"
                }
            ]);

        emailService
            .Setup(x => x.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<SupplierOrderNotification>(),
                It.IsAny<QueueEmailDeliveryOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<EmailConfiguration, SupplierOrderNotification, QueueEmailDeliveryOptions, CancellationToken>((_, _, opts, _) => capturedOptions = opts)
            .ReturnsAsync(new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                Status = OutboundDeliveryStatus.Pending
            });

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest();
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Email,
            EmailSettings = new EmailDeliverySettings
            {
                RecipientEmail = "orders@supplier.test",
                AttachCsv = true
            },
            CsvSettings = new CsvColumnMapping
            {
                Columns = [],
                FileNameTemplate = "Custom_{OrderNumber}.csv",
                QuoteAllFields = true,
                IncludeUtf8Bom = false,
                SanitizeFormulas = false
            }
        }.ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        capturedOptions.ShouldNotBeNull();
        var attachment = capturedOptions!.AdditionalAttachments!.Single();
        attachment.FileName.ShouldBe("Custom_ORD-1001.csv");
        var text = Encoding.UTF8.GetString(attachment.Content);
        text.ShouldStartWith("\"Order Number\",\"SKU\"");
    }

    [Fact]
    public async Task SubmitOrderAsync_Ftp_WithCustomFileNameTemplate_UsesResolvedTemplateFileName()
    {
        var emailConfigurationService = new Mock<IEmailConfigurationService>();
        var emailService = new Mock<IEmailService>();
        var ftpClientFactory = new Mock<IFtpClientFactory>();
        var ftpClient = new Mock<IFtpClient>();
        string? capturedRemotePath = null;

        ftpClientFactory
            .Setup(x => x.CreateClientAsync(It.IsAny<FtpConnectionSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ftpClient.Object);

        ftpClient
            .Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<byte[]>(), false, It.IsAny<CancellationToken>()))
            .Callback<string, byte[], bool, CancellationToken>((path, _, _, _) => capturedRemotePath = path)
            .ReturnsAsync(true);

        var provider = CreateProvider(emailConfigurationService.Object, emailService.Object, ftpClientFactory.Object);
        await ConfigureProviderAsync(provider);

        var request = CreateRequest() with
        {
            OrderDateUtc = new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc)
        };
        request.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = CreateFtpProfile(
            new CsvColumnMapping
            {
                FileNameTemplate = "Belts_{OrderNumber}_{Date:yyyyMMdd}.csv"
            }).ToJson();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue();
        capturedRemotePath.ShouldBe("/orders/Belts_ORD-1001_20260815.csv");
        result.ProviderReference.ShouldBe("ftp:/orders/Belts_ORD-1001_20260815.csv");
    }

    private static SupplierDirectFulfilmentProvider CreateProvider(
        IEmailConfigurationService emailConfigurationService,
        IEmailService emailService,
        IFtpClientFactory ftpClientFactory)
    {
        return new SupplierDirectFulfilmentProvider(
            emailConfigurationService,
            emailService,
            ftpClientFactory,
            new Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv.SupplierDirectCsvGenerator(),
            NullLogger<SupplierDirectFulfilmentProvider>.Instance);
    }

    private static async Task ConfigureProviderAsync(SupplierDirectFulfilmentProvider provider)
    {
        await provider.ConfigureAsync(new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = SupplierDirectProviderDefaults.ProviderKey
        });
    }

    private static SupplierDirectProfile CreateEmailProfile(string? recipientEmail)
    {
        return new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Email,
            EmailSettings = new EmailDeliverySettings
            {
                RecipientEmail = recipientEmail
            }
        };
    }

    private static SupplierDirectProfile CreateFtpProfile(CsvColumnMapping? csvSettings = null)
    {
        return new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Ftp,
            FtpSettings = new FtpDeliverySettings
            {
                Host = "ftp.supplier.test",
                Username = "ftp-user",
                Password = "ftp-pass",
                RemotePath = "/orders",
                Port = 21,
                UseSftp = false
            },
            CsvSettings = csvSettings
        };
    }

    private static SupplierDirectProfile CreateSftpProfile()
    {
        return new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Sftp,
            FtpSettings = new FtpDeliverySettings
            {
                Host = "sftp.supplier.test",
                Username = "sftp-user",
                Password = "sftp-pass",
                RemotePath = "/sftp-orders",
                Port = 22,
                UseSftp = true
            }
        };
    }

    private static FulfilmentOrderRequest CreateRequest()
    {
        return new FulfilmentOrderRequest
        {
            OrderId = Guid.NewGuid(),
            OrderNumber = "ORD-1001",
            ShippingAddress = new FulfilmentAddress
            {
                Name = "Test Customer",
                AddressOne = "123 Test Street",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                CountryCode = "GB"
            },
            LineItems =
            [
                new FulfilmentLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "SKU-001",
                    Name = "Product A",
                    Quantity = 2,
                    UnitPrice = 19.99m
                }
            ],
            ExtendedData = new Dictionary<string, object>
            {
                ["SupplierName"] = "Supplier Inc",
                ["SupplierContactEmail"] = "orders@supplier.test"
            }
        };
    }
}
