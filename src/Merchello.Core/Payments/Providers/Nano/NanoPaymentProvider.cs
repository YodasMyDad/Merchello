using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Nano;

/// <summary>
/// Payment provider for Nano (XNO), a fee-less cryptocurrency.
/// The customer sends an exact XNO amount to the store's account and submits the send block hash;
/// the provider confirms the block on the store's configured Nano node before recording the payment.
/// No API keys or third-party payment processor are involved.
/// </summary>
/// <remarks>
/// The XNO amount is a pure function of the invoice balance, the operator's fixed XNO price and the invoice id
/// (a per-invoice tag below one micro-XNO), so the quote cannot move between checkout display and verification.
/// The block hash is used as the payment transaction id; the unique transaction id index in the payment store means a
/// block can settle at most one invoice.
/// </remarks>
public partial class NanoPaymentProvider : PaymentProviderBase
{
    internal const string ProviderAlias = "nano";
    internal const string MethodAlias = "nano";
    internal const string BlockHashField = "nanoBlockHash";

    private static readonly BigInteger RawPerXno = BigInteger.Pow(10, 30);
    private static readonly BigInteger RawPerMicroXno = BigInteger.Pow(10, 24);
    private static readonly BigInteger RawPerTagUnit = BigInteger.Pow(10, 18);
    private const int TagModulus = 999_999;

    private static readonly Lazy<HttpClient> PublicNodeClient = new(() => new HttpClient(
        UrlSecurityValidator.CreateSafeSocketsHttpHandler())
    {
        Timeout = TimeSpan.FromSeconds(15)
    });

    private static readonly Lazy<HttpClient> PrivateNodeClient = new(() => new HttpClient(
        UrlSecurityValidator.CreateMetadataSafeSocketsHttpHandler())
    {
        Timeout = TimeSpan.FromSeconds(15)
    });

    private readonly ILogger<NanoPaymentProvider> _logger;
    private readonly HttpClient? _httpClientOverride;
    private NanoConfig? _config;

    private sealed record NanoConfig(
        string? Account,
        string? NodeUrl,
        decimal XnoPrice,
        string? PriceCurrency,
        bool AllowPrivateNode)
    {
        public bool IsConfigured =>
            Account is not null && NodeUrl is not null && XnoPrice > 0m && !string.IsNullOrEmpty(PriceCurrency);
    }

    public NanoPaymentProvider(ILogger<NanoPaymentProvider> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Test seam: sends node RPC calls through the given client instead of the SSRF-guarded default clients.
    /// </summary>
    internal NanoPaymentProvider(ILogger<NanoPaymentProvider> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClientOverride = httpClient;
    }

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Nano (XNO)",
        Description = "Accept fee-less Nano (XNO) payments verified on your own Nano node",
        Icon = "icon-coins",
        SupportsRefunds = false,
        SupportsPartialRefunds = false,
        SupportsAuthAndCapture = false,
        RequiresWebhook = false,
        SetupInstructions = """
            ## Nano (XNO) Payment Provider

            Customers send an exact XNO amount to your Nano account and paste the hash of their send block.
            Merchello checks that block on the Nano node you configure before the payment is recorded.

            ### Configuration
            - **Receiving account**: your `nano_` account address.
            - **Node RPC URL**: an HTTPS Nano node RPC endpoint (`block_info` must be enabled).
            - **XNO price**: the price of 1 XNO in the price currency. It is a fixed rate you maintain; no price feed is called.
            - **Price currency**: the invoice currency this rate applies to (for example `EUR`). Invoices in other currencies cannot use Nano.

            ### How the amount is chosen
            The invoice balance is converted at your fixed rate and rounded up to 0.000001 XNO, then a small per-invoice
            tag (less than 0.000001 XNO) is added so each invoice asks for a distinct amount.

            ### Verification
            A payment is accepted only when the block is a confirmed send to your account for exactly the requested amount.
            Underpayments and overpayments are refused with the block hash and amounts in the message, so you can
            reconcile or refund them by hand. Each block can pay only one invoice.

            ### Refunds
            Nano payments cannot be refunded by the provider. Send refunds from your own wallet.
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = MethodAlias,
            DisplayName = "Nano (XNO)",
            Icon = "icon-coins",
            Description = "Pay with Nano (XNO)",
            IntegrationType = PaymentIntegrationType.DirectForm,
            IsExpressCheckout = false,
            DefaultSortOrder = 60,
            ShowInCheckoutByDefault = true,
            MethodType = MethodAlias
        }
    ];

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "account",
                Label = "Receiving Account",
                Description = "Your Nano account address (nano_...)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "nano_..."
            },
            new()
            {
                Key = "nodeUrl",
                Label = "Node RPC URL",
                Description = "HTTPS RPC endpoint of a Nano node with block_info enabled",
                FieldType = ConfigurationFieldType.Url,
                IsRequired = true,
                Placeholder = "https://your-node.example/rpc"
            },
            new()
            {
                Key = "xnoPrice",
                Label = "XNO Price",
                Description = "Price of 1 XNO in the price currency (a fixed rate you maintain)",
                FieldType = ConfigurationFieldType.Number,
                IsRequired = true
            },
            new()
            {
                Key = "priceCurrency",
                Label = "Price Currency",
                Description = "ISO currency code of the XNO price; only invoices in this currency can pay with Nano",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "EUR"
            },
            new()
            {
                Key = "allowPrivateNode",
                Label = "Allow Private Node Address",
                Description = "Allow an HTTP or private-network node URL (for a node on your own server or LAN)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        if (configuration is null)
        {
            _config = null;
            return;
        }

        var allowPrivate = bool.TryParse(configuration.GetValue("allowPrivateNode"), out var ap) && ap;
        var account = NormalizeAccount(configuration.GetValue("account"));

        string? nodeUrl = configuration.GetValue("nodeUrl")?.Trim();
        if (!IsAllowedNodeUrl(nodeUrl, allowPrivate, out var urlError))
        {
            _logger.LogWarning("Nano node URL rejected: {Error}", urlError);
            nodeUrl = null;
        }

        var price = decimal.TryParse(
            configuration.GetValue("xnoPrice"),
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsedPrice) ? parsedPrice : 0m;

        _config = new NanoConfig(
            Account: account,
            NodeUrl: nodeUrl,
            XnoPrice: price,
            PriceCurrency: configuration.GetValue("priceCurrency")?.Trim().ToUpperInvariant(),
            AllowPrivateNode: allowPrivate);
    }

    /// <inheritdoc />
    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { IsConfigured: true } config)
        {
            return Task.FromResult(PaymentSessionResult.Failed("Nano payments are not configured."));
        }

        if (!TryGetExpectedRaw(config, request.InvoiceId, request.Amount, request.Currency, out var expectedRaw, out var error))
        {
            return Task.FromResult(PaymentSessionResult.Failed(error));
        }

        var xno = FormatRawAsXno(expectedRaw);
        return Task.FromResult(new PaymentSessionResult
        {
            Success = true,
            SessionId = $"nano_{request.InvoiceId:N}",
            IntegrationType = PaymentIntegrationType.DirectForm,
            ProviderAlias = ProviderAlias,
            MethodAlias = MethodAlias,
            FormFields =
            [
                new CheckoutFormField
                {
                    Key = BlockHashField,
                    Label = "Nano block hash",
                    Description = $"Send exactly {xno} XNO to {config.Account}, then paste the hash of your send block.",
                    FieldType = CheckoutFieldType.Text,
                    IsRequired = true,
                    Placeholder = "64 hexadecimal characters",
                    ValidationPattern = "^[0-9A-Fa-f]{64}$",
                    ValidationMessage = "Enter the 64-character block hash of your Nano send."
                }
            ]
        });
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { IsConfigured: true } config)
        {
            return PaymentResult.Failed("Nano payments are not configured.");
        }

        if (request.InvoiceId == Guid.Empty)
        {
            return PaymentResult.Failed("Invoice ID is required.");
        }

        if (request.Amount is not > 0m)
        {
            return PaymentResult.Failed("Payment amount must be greater than zero.");
        }

        if (!TryGetExpectedRaw(config, request.InvoiceId, request.Amount.Value, request.CurrencyCode, out var expectedRaw, out var quoteError))
        {
            return PaymentResult.Failed(quoteError);
        }

        var blockHash = (request.FormData?.GetValueOrDefault(BlockHashField) ?? string.Empty).Trim();
        if (!BlockHashRegex().IsMatch(blockHash))
        {
            return PaymentResult.Failed("A 64-character Nano block hash is required.");
        }

        blockHash = blockHash.ToUpperInvariant();

        NanoBlock? block;
        try
        {
            block = await GetBlockAsync(config.NodeUrl!, blockHash, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Nano node lookup failed for block {BlockHash}", blockHash);
            return PaymentResult.Failed("The Nano node could not be reached. Please try again.");
        }

        if (block is null)
        {
            return PaymentResult.Failed("The Nano block was not found.");
        }

        var verifyError = VerifyBlock(block, config.Account!, expectedRaw, blockHash);
        if (verifyError is not null)
        {
            _logger.LogWarning(
                "Nano payment refused for invoice {InvoiceId}: {Reason}",
                request.InvoiceId, verifyError);
            return PaymentResult.Failed(verifyError);
        }

        return new PaymentResult
        {
            Success = true,
            TransactionId = blockHash,
            Status = PaymentResultStatus.Completed,
            Amount = request.Amount,
            ProviderData = new Dictionary<string, object>
            {
                ["blockHash"] = blockHash,
                ["amountRaw"] = expectedRaw.ToString(CultureInfo.InvariantCulture),
                ["account"] = config.Account!,
                ["sender"] = block.SenderAccount ?? string.Empty
            }
        };
    }

    /// <inheritdoc />
    public override Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(RefundResult.Failure("Nano payments must be refunded from your own wallet."));

    // =====================================================
    // Amounts
    // =====================================================

    /// <summary>
    /// Computes the exact raw amount for an invoice: the balance at the fixed rate rounded up to 1 micro-XNO,
    /// plus a per-invoice tag of 1..999999 x 10^18 raw (always below 1 micro-XNO).
    /// </summary>
    internal static BigInteger ComputeExpectedRaw(Guid invoiceId, decimal amount, decimal xnoPrice)
    {
        if (amount <= 0m) throw new ArgumentOutOfRangeException(nameof(amount));
        if (xnoPrice <= 0m) throw new ArgumentOutOfRangeException(nameof(xnoPrice));

        var micro = decimal.Ceiling(amount * 1_000_000m / xnoPrice);
        var raw = new BigInteger(micro) * RawPerMicroXno;
        return raw + (InvoiceTag(invoiceId) * RawPerTagUnit);
    }

    internal static int InvoiceTag(Guid invoiceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"merchello-nano-tag:{invoiceId:N}"));
        var value = BitConverter.ToUInt32(hash, 0);
        return (int)(value % TagModulus) + 1;
    }

    internal static string FormatRawAsXno(BigInteger raw)
    {
        var whole = BigInteger.DivRem(raw, RawPerXno, out var fraction);
        var fractionText = fraction.ToString(CultureInfo.InvariantCulture).PadLeft(30, '0').TrimEnd('0');
        return fractionText.Length == 0
            ? whole.ToString(CultureInfo.InvariantCulture)
            : $"{whole.ToString(CultureInfo.InvariantCulture)}.{fractionText}";
    }

    private static bool TryGetExpectedRaw(
        NanoConfig config,
        Guid invoiceId,
        decimal amount,
        string? currency,
        out BigInteger expectedRaw,
        out string error)
    {
        expectedRaw = BigInteger.Zero;
        error = string.Empty;

        if (!string.Equals(currency?.Trim(), config.PriceCurrency, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Nano is only available for invoices in {config.PriceCurrency}.";
            return false;
        }

        if (amount <= 0m)
        {
            error = "Payment amount must be greater than zero.";
            return false;
        }

        expectedRaw = ComputeExpectedRaw(invoiceId, amount, config.XnoPrice);
        return true;
    }

    // =====================================================
    // Accounts and node URL
    // =====================================================

    /// <summary>
    /// Returns the account in its nano_ form, or null when the text is not a Nano account address.
    /// </summary>
    internal static string? NormalizeAccount(string? account)
    {
        var text = account?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var match = AccountRegex().Match(text);
        return match.Success ? $"nano_{match.Groups["body"].Value}" : null;
    }

    internal static bool IsAllowedNodeUrl(string? nodeUrl, bool allowPrivate, out string error)
    {
        if (allowPrivate)
        {
            if (Uri.TryCreate(nodeUrl, UriKind.Absolute, out var parsed) &&
                (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp))
            {
                error = string.Empty;
                return true;
            }

            error = "Node URL must be an absolute HTTP or HTTPS URL.";
            return false;
        }

        return UrlSecurityValidator.TryValidatePublicHttpUrl(nodeUrl, requireHttps: true, out _, out error);
    }

    // =====================================================
    // Node RPC
    // =====================================================

    internal sealed record NanoBlock(
        string? Subtype,
        string? DestinationAccount,
        string? SenderAccount,
        string? AmountRaw,
        bool Confirmed);

    internal static string? VerifyBlock(NanoBlock block, string account, BigInteger expectedRaw, string blockHash)
    {
        if (!string.Equals(block.Subtype, "send", StringComparison.Ordinal))
        {
            return "The Nano block is not a send block.";
        }

        if (!string.Equals(NormalizeAccount(block.DestinationAccount), account, StringComparison.Ordinal))
        {
            return "The Nano block was not sent to this store's account.";
        }

        if (!block.Confirmed)
        {
            return "The Nano block is not confirmed yet. Please try again in a moment.";
        }

        if (!BigInteger.TryParse(block.AmountRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var paidRaw))
        {
            return "The Nano node returned an invalid amount.";
        }

        if (paidRaw < expectedRaw)
        {
            return $"Underpayment: block {blockHash} sent {FormatRawAsXno(paidRaw)} XNO, but {FormatRawAsXno(expectedRaw)} XNO is due. Please contact the store.";
        }

        if (paidRaw > expectedRaw)
        {
            return $"Overpayment: block {blockHash} sent {FormatRawAsXno(paidRaw)} XNO, but exactly {FormatRawAsXno(expectedRaw)} XNO is due. Please contact the store.";
        }

        return null;
    }

    private async Task<NanoBlock?> GetBlockAsync(string nodeUrl, string blockHash, CancellationToken cancellationToken)
    {
        var client = _httpClientOverride
            ?? (_config?.AllowPrivateNode == true ? PrivateNodeClient.Value : PublicNodeClient.Value);

        var payload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["action"] = "block_info",
            ["json_block"] = "true",
            ["hash"] = blockHash
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(nodeUrl, content, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Nano node returned HTTP {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ParseBlockInfo(json.RootElement);
    }

    internal static NanoBlock? ParseBlockInfo(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
        {
            return null;
        }

        string? GetString(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        root.TryGetProperty("contents", out var contents);

        return new NanoBlock(
            Subtype: GetString(root, "subtype"),
            DestinationAccount: GetString(contents, "link_as_account"),
            SenderAccount: GetString(root, "block_account"),
            AmountRaw: GetString(root, "amount"),
            Confirmed: string.Equals(GetString(root, "confirmed"), "true", StringComparison.Ordinal));
    }

    [GeneratedRegex("^(?:nano|xrb)_(?<body>[13][13456789abcdefghijkmnopqrstuwxyz]{59})$")]
    private static partial Regex AccountRegex();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex BlockHashRegex();
}
