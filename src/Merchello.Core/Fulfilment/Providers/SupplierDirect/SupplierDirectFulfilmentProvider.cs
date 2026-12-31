using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect;

/// <summary>
/// Built-in fulfilment provider for direct supplier order transmission.
/// Supports email delivery plus FTP/SFTP file transfer.
/// </summary>
public sealed class SupplierDirectFulfilmentProvider : FulfilmentProviderBase
{
    private readonly IEmailConfigurationService _emailConfigurationService;
    private readonly IEmailService _emailService;
    private readonly IFtpClientFactory _ftpClientFactory;
    private readonly SupplierDirectCsvGenerator _csvGenerator;
    private readonly ILogger<SupplierDirectFulfilmentProvider> _logger;
    private readonly IProviderSettingsProtector _settingsProtector;

    private const bool SendCopyToStore = true;
    private const bool FtpPassiveMode = true;
    private const bool FtpUseTls = true;
    private const int TimeoutSeconds = SupplierDirectProviderDefaults.DefaultTimeoutSeconds;

    /// <summary>
    /// How long the delivery of one file may take in all. The payment that starts it and the retries of all other orders
    /// wait for it, so it must end when a server stops answering.
    /// </summary>
    internal TimeSpan FileDeliveryLimit { get; init; } = TimeSpan.FromSeconds(4 * TimeoutSeconds);

    public SupplierDirectFulfilmentProvider(
        IEmailConfigurationService emailConfigurationService,
        IEmailService emailService,
        IFtpClientFactory ftpClientFactory,
        SupplierDirectCsvGenerator csvGenerator,
        ILogger<SupplierDirectFulfilmentProvider> logger,
        IProviderSettingsProtector? providerSettingsProtector = null)
    {
        _emailConfigurationService = emailConfigurationService;
        _emailService = emailService;
        _ftpClientFactory = ftpClientFactory;
        _csvGenerator = csvGenerator;
        _logger = logger;
        _settingsProtector = providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    }

    /// <inheritdoc />
    public override FulfilmentProviderMetadata Metadata => new()
    {
        Key = SupplierDirectProviderDefaults.ProviderKey,
        DisplayName = SupplierDirectProviderDefaults.DisplayName,
        Description = SupplierDirectProviderDefaults.Description,
        Icon = "icon-mailbox",
        IconSvg = SupplierDirectIcon.Svg,
        SetupInstructions = SupplierDirectProviderDefaults.SetupInstructions,
        SupportsOrderSubmission = true,
        RecognisesRepeatedOrders = true, // Checks the queued emails, or the files on the supplier's server.
        SupportsOrderCancellation = false, // Can't "unsend" deliveries.
        SupportsWebhooks = false,
        SupportsPolling = false,
        SupportsProductSync = false,
        SupportsInventorySync = false,
        CreatesShipmentOnSubmission = true,
        ApiStyle = FulfilmentApiStyle.Sftp
    };

    #region Configuration

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([]);
    }

    /// <inheritdoc />
    public override ValueTask ConfigureAsync(
        FulfilmentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        return base.ConfigureAsync(configuration, cancellationToken);
    }

    #endregion

    #region Order Submission

    /// <inheritdoc />
    public override async Task<FulfilmentOrderResult> SubmitOrderAsync(
        FulfilmentOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        var profile = ResolveSupplierProfile(request.ExtendedData);

        var supplierName = request.ExtendedData.GetValueOrDefault("SupplierName")?.UnwrapJsonElement()?.ToString() ?? "Unknown Supplier";
        var supplierEmail = request.ExtendedData.GetValueOrDefault("SupplierContactEmail")?.UnwrapJsonElement()?.ToString();

        if (profile == null)
        {
            return FulfilmentOrderResult.Refused(
                $"Supplier '{supplierName}' is missing a Supplier Direct delivery profile. Configure Email/FTP/SFTP on the supplier before submitting orders.",
                ErrorClassification.ConfigurationError.ToString());
        }

        var deliveryMethod = ResolveDeliveryMethod(request.ExtendedData, profile);

        return deliveryMethod switch
        {
            SupplierDirectDeliveryMethod.Email => await SubmitViaEmailAsync(
                request,
                supplierName,
                supplierEmail,
                profile,
                cancellationToken),
            SupplierDirectDeliveryMethod.Ftp => await SubmitViaFileTransferAsync(
                request,
                profile,
                useSftp: false,
                cancellationToken),
            SupplierDirectDeliveryMethod.Sftp => await SubmitViaFileTransferAsync(
                request,
                profile,
                useSftp: true,
                cancellationToken),
            _ => FulfilmentOrderResult.Failed($"Unknown delivery method: {deliveryMethod}")
        };
    }

    private async Task<FulfilmentOrderResult> SubmitViaEmailAsync(
        FulfilmentOrderRequest request,
        string supplierName,
        string? supplierEmail,
        SupplierDirectProfile profile,
        CancellationToken cancellationToken)
    {
        var explicitEmail = GetExtendedDataString(request.ExtendedData, SupplierDirectExtendedDataKeys.OrderEmail);
        var profileEmail = profile.EmailSettings?.RecipientEmail;
        var targetEmail = FirstNonEmpty(explicitEmail, profileEmail, supplierEmail);

        if (string.IsNullOrWhiteSpace(targetEmail))
        {
            return FulfilmentOrderResult.Refused(
                "No supplier email address configured. Set Supplier Direct email recipient or supplier contact email.",
                ErrorClassification.ConfigurationError.ToString());
        }

        var subjectTemplate = string.IsNullOrWhiteSpace(profile.EmailSettings?.SubjectTemplate)
            ? SupplierDirectProviderDefaults.DefaultEmailSubjectTemplate
            : profile.EmailSettings.SubjectTemplate.Trim();

        if (!SupplierDirectTemplateResolver.TryValidateTemplate(subjectTemplate, out var subjectValidationError))
        {
            return FulfilmentOrderResult.Refused(
                $"Invalid email subject template: {subjectValidationError}",
                ErrorClassification.ConfigurationError.ToString());
        }

        string resolvedSubject;
        try
        {
            resolvedSubject = SupplierDirectTemplateResolver.Resolve(
                subjectTemplate,
                request,
                supplierName,
                rejectLineBreaks: true);
        }
        catch (ArgumentException ex)
        {
            return FulfilmentOrderResult.Refused(
                $"Invalid email subject: {ex.Message}",
                ErrorClassification.ConfigurationError.ToString());
        }

        var emailConfigs = await _emailConfigurationService.GetEnabledByTopicAsync(
            Constants.EmailTopics.FulfilmentSupplierOrder,
            cancellationToken);

        // An email that was queued by an earlier attempt goes out by itself.
        var queuedDeliveries = request.MayHaveArrivedBefore
            ? await _emailService.GetActiveDeliveriesAsync(
                Constants.EmailTopics.FulfilmentSupplierOrder, request.OrderId, cancellationToken)
            : new Dictionary<Guid, Guid>();

        if (emailConfigs.Count == 0 && queuedDeliveries.Count == 0)
        {
            return FulfilmentOrderResult.Refused(
                $"No enabled email configuration found for topic '{Constants.EmailTopics.FulfilmentSupplierOrder}'.",
                ErrorClassification.ConfigurationError.ToString());
        }

        var attachCsv = profile.EmailSettings?.AttachCsv == true;
        var useEmptyBody = attachCsv && profile.EmailSettings?.UseEmptyBody == true;
        IReadOnlyList<EmailAttachmentResult>? csvAttachments = null;
        string? attachmentFileName = null;

        if (attachCsv)
        {
            try
            {
                var csvMapping = ResolveCsvMapping(profile);
                var csvBytes = _csvGenerator.Generate(request, csvMapping);
                attachmentFileName = ResolveFileName(request, csvMapping);
                csvAttachments =
                [
                    new EmailAttachmentResult
                    {
                        Content = csvBytes,
                        FileName = attachmentFileName,
                        ContentType = "text/csv"
                    }
                ];
            }
            catch (Exception ex)
            {
                var classification = SupplierDirectErrorClassifier.Classify(ex);
                var safeError = SupplierDirectSecretRedactor.RedactSecrets(ex.Message);
                _logger.LogError(
                    ex,
                    "Failed to generate CSV attachment for supplier order {OrderNumber}.",
                    request.OrderNumber);
                return FulfilmentOrderResult.Refused(
                    $"Failed to generate supplier order CSV attachment: {safeError}",
                    classification.ToString());
            }
        }

        var notification = new SupplierOrderNotification(
            request,
            supplierName,
            targetEmail,
            resolvedSubject);
        var profileCcAddresses = profile.EmailSettings?.CcAddresses;

        Guid? firstQueuedDeliveryId = queuedDeliveries.Count > 0 ? queuedDeliveries.Values.First() : null;
        var isRefused = true;
        List<string> queueErrors = [];

        foreach (var config in emailConfigs.Where(c => !queuedDeliveries.ContainsKey(c.Id)))
        {
            try
            {
                var runtimeConfig = BuildRuntimeEmailConfiguration(
                    config,
                    targetEmail,
                    resolvedSubject,
                    SendCopyToStore,
                    profileCcAddresses);
                var delivery = attachCsv
                    ? await _emailService.QueueDeliveryAsync(
                        runtimeConfig,
                        notification,
                        new QueueEmailDeliveryOptions
                        {
                            EntityId = request.OrderId,
                            EntityType = "Order",
                            UseEmptyPlainTextBody = useEmptyBody,
                            AdditionalAttachments = csvAttachments,
                            FailOnAttachmentError = true
                        },
                        cancellationToken)
                    : await _emailService.QueueDeliveryAsync(
                        runtimeConfig,
                        notification,
                        request.OrderId,
                        "Order",
                        cancellationToken);

                if (delivery == null)
                {
                    queueErrors.Add($"{config.Name}: Queueing failed");
                    continue;
                }

                if (delivery.Status == OutboundDeliveryStatus.Failed || delivery.Status == OutboundDeliveryStatus.Abandoned)
                {
                    queueErrors.Add($"{config.Name}: {delivery.ErrorMessage ?? "Queueing failed"}");
                    continue;
                }

                firstQueuedDeliveryId ??= delivery.Id;
            }
            catch (Exception ex)
            {
                var safeError = SupplierDirectSecretRedactor.RedactSecrets(ex.Message);
                queueErrors.Add($"{config.Name}: {safeError}");
                isRefused = false;
            }
        }

        if (!firstQueuedDeliveryId.HasValue)
        {
            var error = queueErrors.Count > 0
                ? string.Join("; ", queueErrors)
                : "Failed to queue supplier order email.";
            return FulfilmentOrderResult.Failed(error, ErrorClassification.Unknown.ToString()) with { IsRefused = isRefused };
        }

        var providerReference = $"email:{firstQueuedDeliveryId.Value}";
        _logger.LogInformation(
            "Supplier order {OrderNumber} queued for email delivery to {SupplierEmail}. Reference: {Reference}",
            request.OrderNumber,
            targetEmail,
            providerReference);

        var resultExtendedData = new Dictionary<string, object>
        {
            ["SupplierEmail"] = targetEmail,
            ["DeliveryMethod"] = SupplierDirectDeliveryMethod.Email.ToString()
        };

        if (!string.IsNullOrWhiteSpace(attachmentFileName))
        {
            resultExtendedData["FileName"] = attachmentFileName;
        }

        return new FulfilmentOrderResult
        {
            Success = true,
            ProviderReference = providerReference,
            ExtendedData = resultExtendedData
        };
    }

    private async Task<FulfilmentOrderResult> SubmitViaFileTransferAsync(
        FulfilmentOrderRequest request,
        SupplierDirectProfile profile,
        bool useSftp,
        CancellationToken cancellationToken)
    {
        var resolvedTransfer = ResolveTransferSettings(profile, request.ExtendedData, useSftp);
        var validationErrors = GetTransferValidationErrors(resolvedTransfer).ToList();
        if (validationErrors.Count > 0)
        {
            return FulfilmentOrderResult.Failed(
                string.Join("; ", validationErrors),
                ErrorClassification.ConfigurationError.ToString());
        }

        var isContacted = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(FileDeliveryLimit);
        try
        {
            var csvMapping = ResolveCsvMapping(profile);
            var csvBytes = _csvGenerator.Generate(request, csvMapping);
            var fileName = ResolveFileName(request, csvMapping);
            var remoteFolder = BuildRemoteFilePath(resolvedTransfer.ConnectionSettings.RemotePath, string.Empty);
            var uploadMode = resolvedTransfer.ConnectionSettings.UseSftp ? "SFTP" : "FTP";

            await using var client = await _ftpClientFactory.CreateClientAsync(resolvedTransfer.ConnectionSettings, limit.Token);
            isContacted = true;
            var remoteFilePath = await SupplierOrderFile.DeliverAsync(
                client,
                $"{resolvedTransfer.ConnectionSettings.Host}:{resolvedTransfer.ConnectionSettings.Port}",
                remoteFolder,
                CsvSanitizer.SanitizeFileName(fileName),
                request,
                csvBytes,
                limit.Token);
            if (remoteFilePath == null)
            {
                return FulfilmentOrderResult.Unclear(
                    $"An earlier attempt was interrupted, and the file {remoteFolder}{fileName} is not on the server now. The supplier may have collected it.",
                    ErrorClassification.Unknown.ToString());
            }

            var referencePrefix = resolvedTransfer.ConnectionSettings.UseSftp ? "sftp" : "ftp";
            var providerReference = $"{referencePrefix}:{remoteFilePath}";

            _logger.LogInformation(
                "Supplier order {OrderNumber} uploaded via {Mode} to {RemotePath}. Reference: {Reference}",
                request.OrderNumber,
                uploadMode,
                remoteFilePath,
                providerReference);

            return new FulfilmentOrderResult
            {
                Success = true,
                ProviderReference = providerReference,
                ExtendedData = new Dictionary<string, object>
                {
                    ["DeliveryMethod"] = resolvedTransfer.ConnectionSettings.UseSftp
                        ? SupplierDirectDeliveryMethod.Sftp.ToString()
                        : SupplierDirectDeliveryMethod.Ftp.ToString(),
                    ["RemotePath"] = remoteFilePath,
                    ["FileName"] = remoteFilePath[remoteFolder.Length..]
                }
            };
        }
        catch (Exception ex)
        {
            var cause = ex is FileNotDeliveredException { InnerException: { } reason } ? reason : ex;
            var classification = SupplierDirectErrorClassifier.Classify(cause);
            var safeError = cause is OperationCanceledException && !cancellationToken.IsCancellationRequested
                ? $"{resolvedTransfer.ConnectionSettings.Host} did not finish within {FileDeliveryLimit.TotalSeconds:0} seconds."
                : SupplierDirectSecretRedactor.RedactSecrets(ex.Message);

            _logger.LogError(
                "Supplier order file transfer failed for {OrderNumber}. Classification: {Classification}. Error: {Error}",
                request.OrderNumber,
                classification,
                safeError);

            return FulfilmentOrderResult.Failed(
                $"Supplier order file transfer failed: {safeError}",
                classification.ToString()) with { IsRefused = !isContacted || ex is FileNotDeliveredException };
        }
    }

    #endregion

    #region Connection Testing

    /// <inheritdoc />
    public override async Task<FulfilmentConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        var emailConfigs = await _emailConfigurationService.GetEnabledByTopicAsync(
            Constants.EmailTopics.FulfilmentSupplierOrder,
            cancellationToken);

        var emailSummary = emailConfigs.Count > 0
            ? $"{emailConfigs.Count} email config(s)"
            : "no email topic configuration";

        return new FulfilmentConnectionTestResult
        {
            Success = true,
            ProviderVersion = "1.0",
            AccountName = $"Supplier Direct (per-supplier only, {emailSummary})"
        };
    }

    #endregion

    private static SupplierDirectProfile? ResolveSupplierProfile(IReadOnlyDictionary<string, object> extendedData)
    {
        var rawProfile = GetExtendedDataString(extendedData, SupplierDirectExtendedDataKeys.Profile);
        return SupplierDirectProfile.FromJson(rawProfile);
    }

    private static SupplierDirectDeliveryMethod ResolveDeliveryMethod(
        IReadOnlyDictionary<string, object> extendedData,
        SupplierDirectProfile profile)
    {
        var methodValue = GetExtendedDataString(extendedData, SupplierDirectExtendedDataKeys.DeliveryMethod);
        if (Enum.TryParse<SupplierDirectDeliveryMethod>(methodValue, true, out var explicitMethod))
        {
            return explicitMethod;
        }

        return profile.DeliveryMethod;
    }

    private static EmailConfiguration BuildRuntimeEmailConfiguration(
        EmailConfiguration source,
        string targetEmail,
        string subject,
        bool sendCopyToStore,
        IEnumerable<string>? additionalCcAddresses)
    {
        return new EmailConfiguration
        {
            Id = source.Id,
            StoreId = source.StoreId,
            Name = source.Name,
            Topic = source.Topic,
            Enabled = source.Enabled,
            TemplatePath = source.TemplatePath,
            ToExpression = targetEmail,
            CcExpression = BuildCcExpression(source.CcExpression, additionalCcAddresses, sendCopyToStore),
            BccExpression = sendCopyToStore ? source.BccExpression : null,
            FromExpression = source.FromExpression,
            ReplyToExpression = source.ReplyToExpression,
            SubjectExpression = subject,
            Description = source.Description,
            DateCreated = source.DateCreated,
            DateModified = source.DateModified,
            TotalSent = source.TotalSent,
            TotalFailed = source.TotalFailed,
            LastSentUtc = source.LastSentUtc,
            ExtendedData = new Dictionary<string, object>(source.ExtendedData),
            AttachmentAliases = source.AttachmentAliases.ToList(),
            UseCustomCopy = source.UseCustomCopy,
            HeadingExpression = source.HeadingExpression,
            BodyContent = source.BodyContent,
            CtaLabelExpression = source.CtaLabelExpression,
            CtaUrlExpression = source.CtaUrlExpression,
            FooterCopyExpression = source.FooterCopyExpression,
            IncludeOrderSummary = source.IncludeOrderSummary
        };
    }

    private static string? BuildCcExpression(
        string? sourceCcExpression,
        IEnumerable<string>? additionalCcAddresses,
        bool includeSourceCcExpression)
    {
        var additional = additionalCcAddresses?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        var includeSource = includeSourceCcExpression && !string.IsNullOrWhiteSpace(sourceCcExpression);
        if (!includeSource && additional.Count == 0)
        {
            return null;
        }

        if (!includeSource)
        {
            return string.Join(", ", additional);
        }

        if (additional.Count == 0)
        {
            return sourceCcExpression;
        }

        return $"{sourceCcExpression}, {string.Join(", ", additional)}";
    }

    private ResolvedTransferSettings ResolveTransferSettings(
        SupplierDirectProfile profile,
        IReadOnlyDictionary<string, object>? extendedData,
        bool useSftp)
    {
        var profileFtp = profile.FtpSettings;

        var host = FirstNonEmpty(
            GetExtendedDataString(extendedData, SupplierDirectExtendedDataKeys.FtpHost),
            profileFtp?.Host);

        var username = FirstNonEmpty(
            GetExtendedDataString(extendedData, SupplierDirectExtendedDataKeys.FtpUsername),
            profileFtp?.Username);

        var rawPassword = FirstNonEmpty(
            GetExtendedDataString(extendedData, SupplierDirectExtendedDataKeys.FtpPassword),
            profileFtp?.Password);
        var password = UnprotectPassword(rawPassword);

        var defaultPort = useSftp
            ? SupplierDirectProviderDefaults.DefaultSftpPort
            : SupplierDirectProviderDefaults.DefaultFtpPort;
        var port = GetExtendedDataInt(extendedData, SupplierDirectExtendedDataKeys.FtpPort)
                   ?? profileFtp?.Port
                   ?? defaultPort;

        var remotePath = FirstNonEmpty(
            GetExtendedDataString(extendedData, SupplierDirectExtendedDataKeys.FtpRemotePath),
            profileFtp?.RemotePath,
            SupplierDirectProviderDefaults.DefaultRemotePath)
            ?? SupplierDirectProviderDefaults.DefaultRemotePath;

        var fingerprint = FirstNonEmpty(
            GetExtendedDataString(extendedData, SupplierDirectExtendedDataKeys.SftpHostFingerprint),
            profileFtp?.HostFingerprint);

        return new ResolvedTransferSettings
        {
            ConnectionSettings = new FtpConnectionSettings
            {
                Host = host ?? string.Empty,
                Port = port,
                Username = username ?? string.Empty,
                Password = password ?? string.Empty,
                RemotePath = CsvSanitizer.SanitizeRemotePath(remotePath),
                UseSftp = useSftp,
                HostFingerprint = fingerprint,
                UsePassiveMode = FtpPassiveMode,
                UseTls = !useSftp && FtpUseTls,
                TimeoutSeconds = TimeoutSeconds
            }
        };
    }

    private static CsvColumnMapping ResolveCsvMapping(SupplierDirectProfile profile)
    {
        if (profile.CsvSettings == null)
        {
            return CsvColumnMapping.Default;
        }

        var columns = profile.CsvSettings.Columns.Count > 0
            ? new Dictionary<string, string>(profile.CsvSettings.Columns)
            : new Dictionary<string, string>(CsvColumnMapping.Default.Columns);

        var staticColumns = profile.CsvSettings.StaticColumns.Count > 0
            ? new Dictionary<string, string>(profile.CsvSettings.StaticColumns)
            : new Dictionary<string, string>();

        return new CsvColumnMapping
        {
            Columns = columns,
            StaticColumns = staticColumns,
            FileNameTemplate = profile.CsvSettings.FileNameTemplate,
            QuoteAllFields = profile.CsvSettings.QuoteAllFields,
            IncludeUtf8Bom = profile.CsvSettings.IncludeUtf8Bom,
            SanitizeFormulas = profile.CsvSettings.SanitizeFormulas
        };
    }

    private static IEnumerable<string> GetTransferValidationErrors(ResolvedTransferSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ConnectionSettings.Host))
        {
            yield return "FTP/SFTP host is required";
        }

        if (string.IsNullOrWhiteSpace(settings.ConnectionSettings.Username))
        {
            yield return "FTP/SFTP username is required";
        }

        if (string.IsNullOrWhiteSpace(settings.ConnectionSettings.Password))
        {
            yield return "FTP/SFTP password is required";
        }

        if (settings.ConnectionSettings.Port is <= 0 or > 65535)
        {
            yield return "FTP/SFTP port must be between 1 and 65535";
        }
        else if (!string.IsNullOrWhiteSpace(settings.ConnectionSettings.Host) &&
                 !Shared.Security.UrlSecurityValidator.TryValidatePublicHost(
                     settings.ConnectionSettings.Host,
                     settings.ConnectionSettings.Port,
                     out var hostError))
        {
            yield return $"FTP/SFTP host is not allowed: {hostError}";
        }

        if (settings.ConnectionSettings.TimeoutSeconds <= 0)
        {
            yield return "TimeoutSeconds must be greater than 0";
        }
    }

    private static string ResolveFileName(FulfilmentOrderRequest request, CsvColumnMapping csvMapping)
    {
        var resolved = SupplierDirectCsvGenerator.GenerateFileName(request, csvMapping.FileNameTemplate);
        return string.IsNullOrWhiteSpace(resolved)
            ? SupplierDirectCsvGenerator.GenerateFileName(request)
            : resolved;
    }

    private static string BuildRemoteFilePath(string remoteDirectory, string fileName)
    {
        var safeRemotePath = CsvSanitizer.SanitizeRemotePath(remoteDirectory);
        if (!safeRemotePath.EndsWith('/'))
        {
            safeRemotePath += '/';
        }

        var safeFileName = CsvSanitizer.SanitizeFileName(fileName);
        return $"{safeRemotePath}{safeFileName}";
    }

    private static string? GetExtendedDataString(IReadOnlyDictionary<string, object>? extendedData, string key)
    {
        if (extendedData == null || !extendedData.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.UnwrapJsonElement()?.ToString();
    }

    private static int? GetExtendedDataInt(IReadOnlyDictionary<string, object>? extendedData, string key)
    {
        var raw = GetExtendedDataString(extendedData, key);
        return int.TryParse(raw, out var parsed) ? parsed : null;
    }

    private string? UnprotectPassword(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || !_settingsProtector.IsProtected(password))
        {
            return password;
        }

        return _settingsProtector.Unprotect(password);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }
}
