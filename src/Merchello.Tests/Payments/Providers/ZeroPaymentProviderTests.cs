using System.Globalization;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.BuiltIn;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class ZeroPaymentProviderTests
{
    private readonly ZeroPaymentProvider _provider = new();

    [Fact]
    public async Task CreatePaymentSessionAsync_WithZeroAmountAndValidInvoiceId_Succeeds()
    {
        var invoiceId = Guid.NewGuid();

        var result = await _provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 0m,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeTrue();
        result.SessionId.ShouldBe($"zero-{invoiceId:N}");
        result.IntegrationType.ShouldBe(PaymentIntegrationType.DirectForm);
    }

    [Theory]
    [InlineData("0.01")]
    [InlineData("100.0")]
    [InlineData("-1.0")]
    public async Task CreatePaymentSessionAsync_WithNonZeroAmount_ReturnsFailure(string amountText)
    {
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);
        var result = await _provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = amount,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithEmptyInvoiceId_SucceedsWithGeneratedSessionId()
    {
        var result = await _provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.Empty,
            Amount = 0m,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.DirectForm);
        result.SessionId.ShouldNotBeNullOrWhiteSpace();
        result.SessionId!.ShouldStartWith("zero-");
        result.SessionId.ShouldNotBe($"zero-{Guid.Empty:N}");
    }

    [Fact]
    public async Task ProcessPaymentAsync_WithZeroAmountAndValidInvoiceId_ReturnsCompleted()
    {
        var invoiceId = Guid.NewGuid();

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "zero",
            Amount = 0m
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe($"zero-{invoiceId:N}");
        result.Amount.ShouldBe(0m);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0.01")]
    [InlineData("50.0")]
    [InlineData("-0.01")]
    public async Task ProcessPaymentAsync_WithNullOrNonZeroAmount_ReturnsFailure(string? amountText)
    {
        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "zero",
            Amount = amountText is not null ? decimal.Parse(amountText, CultureInfo.InvariantCulture) : null
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ProcessPaymentAsync_WithEmptyInvoiceId_ReturnsFailure()
    {
        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.Empty,
            ProviderAlias = "zero",
            Amount = 0m
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
    }
}
