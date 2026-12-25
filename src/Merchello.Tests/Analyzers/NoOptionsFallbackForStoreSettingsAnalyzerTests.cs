using Merchello.ArchitectureAnalyzers.Analyzers;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// MERCH048: a store never goes on with appsettings because its own settings could not be read.
/// </summary>
public class NoOptionsFallbackForStoreSettingsAnalyzerTests
{
    private const string Types = """
        using System;
        using System.Threading.Tasks;

        namespace Microsoft.Extensions.Options { public interface IOptions<T> { T Value { get; } } }
        namespace Merchello.Core.Settings
        {
            using Microsoft.Extensions.Options;

            public class MerchelloSettings { public string StoreCurrencyCode { get; set; } = "USD"; }
            public class MerchelloStoreRuntimeSettings { public MerchelloSettings Merchello { get; } = new(); }
            public class StoreSettingsUnavailableException : InvalidOperationException { }
            public interface IMerchelloStoreSettingsService
            {
                MerchelloStoreRuntimeSettings GetRuntimeSettings();
                Task<MerchelloStoreRuntimeSettings> GetRuntimeSettingsAsync();
                MerchelloStoreRuntimeSettings? TryGetCachedRuntimeSettings();
            }

            public class Reader(IMerchelloStoreSettingsService? service, IOptions<MerchelloSettings> options)
            {
                private readonly MerchelloSettings _settings = options.Value;
                public string? LastError;
                private Task ChargeAsync(string currency) => Task.CompletedTask;
                private static bool IsMissingTable(Exception ex) => ex.Message.Length == 0;
                private bool Log(Exception ex) { LastError = ex.Message; return true; }

        """;

    [Theory]
    [InlineData("a field in the catch", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch { return _settings.StoreCurrencyCode; }
        }
        """)]
    [InlineData("options after the try, and a filter that lets the failed read in", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (Exception ex) when (ex is not OperationCanceledException) { LastError = ex.Message; }
            return options.Value.StoreCurrencyCode;
        }
        """)]
    [InlineData("a fallback variable from before the try", """
        public async Task<string> Read()
        {
            var currency = options.Value.StoreCurrencyCode;
            try { currency = (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (InvalidOperationException) { }
            return currency;
        }
        """)]
    [InlineData("null for the caller to replace", """
        public async Task<MerchelloStoreRuntimeSettings?> Read()
        {
            try { return await service!.GetRuntimeSettingsAsync(); }
            catch (StoreSettingsUnavailableException) { return null; }
        }
        """)]
    [InlineData("a fixed default instead of options", """
        public async Task Read()
        {
            var currency = "USD";
            try { currency = (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (Exception ex) { LastError = ex.Message; }
            await ChargeAsync(currency);
        }
        """)]
    [InlineData("a sync read", """
        public string Read()
        {
            try { return service!.GetRuntimeSettings().Merchello.StoreCurrencyCode; }
            catch (Exception) { return _settings.StoreCurrencyCode; }
        }
        """)]
    [InlineData("only one error goes on", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (Exception ex)
            {
                if (ex.Message.Length > 5) { throw; }
                return _settings.StoreCurrencyCode;
            }
        }
        """)]
    [InlineData("a filter that only writes a log", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (Exception ex) when (Log(ex)) { return _settings.StoreCurrencyCode; }
        }
        """)]
    [InlineData("the error of the settings, with a filter", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (StoreSettingsUnavailableException ex) when (IsMissingTable(ex)) { return _settings.StoreCurrencyCode; }
        }
        """)]
    [InlineData("a fixed default, with other work in the try", """
        public async Task Read()
        {
            var currency = "USD";
            try
            {
                var settings = await service!.GetRuntimeSettingsAsync();
                currency = settings.Merchello.StoreCurrencyCode;
                await ChargeAsync("nothing");
            }
            catch (Exception ex) { LastError = ex.Message; }
            await ChargeAsync(currency);
        }
        """)]
    [InlineData("a fixed default read directly, with other work in the try", """
        public async Task Read()
        {
            var currency = "USD";
            try
            {
                await ChargeAsync("nothing");
                currency = (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
            }
            catch (Exception ex) { LastError = ex.Message; }
            await ChargeAsync(currency);
        }
        """)]
    [InlineData("cached settings without a read", """
        public string Read() => service?.TryGetCachedRuntimeSettings()?.Merchello.StoreCurrencyCode ?? _settings.StoreCurrencyCode;
        """)]
    public async Task ReplacedSettings_AreReported(string reason, string member) =>
        (await CountAsync(member)).ShouldBe(1, reason);

    [Theory]
    [InlineData("options only when there is no service", """
        public async Task<MerchelloSettings> Read() =>
            service == null ? _settings : (await service.GetRuntimeSettingsAsync()).Merchello;
        """)]
    [InlineData("the error goes on", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (Exception ex) { LastError = ex.Message; throw; }
        }
        """)]
    [InlineData("the whole work failed", """
        public async Task<bool> Read()
        {
            try
            {
                var settings = service == null ? _settings : (await service.GetRuntimeSettingsAsync()).Merchello;
                await ChargeAsync(settings.StoreCurrencyCode);
                return true;
            }
            catch (Exception ex) { LastError = ex.Message; return false; }
        }
        """)]
    [InlineData("another error is caught", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (OperationCanceledException) { return ""; }
            catch (Exception ex) when (IsMissingTable(ex)) { return _settings.StoreCurrencyCode; }
        }
        """)]
    [InlineData("every branch throws, or all but another error", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (InvalidOperationException ex) { if (ex.Message.Length > 5) { throw; } else { throw new Exception("", ex); } }
            catch (Exception ex) { if (!IsMissingTable(ex)) { throw; } return _settings.StoreCurrencyCode; }
        }
        """)]
    [InlineData("one of two other errors is caught", """
        public async Task<string> Read()
        {
            try { return (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode; }
            catch (Exception ex) when (IsMissingTable(ex) || IsMissingTable(ex.InnerException!)) { return _settings.StoreCurrencyCode; }
        }
        """)]
    [InlineData("the work failed and its result is used", """
        public async Task<bool> Read()
        {
            string? receipt = null;
            var currency = "";
            try
            {
                var settings = await service!.GetRuntimeSettingsAsync();
                currency = settings.Merchello.StoreCurrencyCode;
                await ChargeAsync(currency);
                receipt = string.Concat(settings.Merchello.StoreCurrencyCode, "1");
            }
            catch (Exception ex) { LastError = ex.Message; }
            return receipt != null;
        }
        """)]
    [InlineData("the catch leaves", """
        public async Task Read()
        {
            var currency = "USD";
            try
            {
                currency = (await service!.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
                await ChargeAsync(currency);
            }
            catch (Exception ex) { LastError = ex.Message; return; }
            await ChargeAsync(currency);
        }
        """)]
    [InlineData("cached settings, or else a read", """
        public async Task<string> Read() =>
            (service!.TryGetCachedRuntimeSettings() ?? await service.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
        """)]
    public async Task OtherReads_AreAllowed(string reason, string member) =>
        (await CountAsync(member)).ShouldBe(0, reason);

    private static async Task<int> CountAsync(string member)
    {
        var diagnostics = await AuditBatchB39bAnalyzerHardeningTests.RunAnalyzerAsync(
            new NoOptionsFallbackForStoreSettingsAnalyzer(),
            "#nullable enable\n" + Types + member + "\n}}");
        return diagnostics.Count(x => x.Id == "MERCH048");
    }
}
