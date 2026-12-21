using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.AddressLookup.Providers.BuiltIn;
using Merchello.Core.AddressLookup.Providers.Models;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.AddressLookup;

/// <summary>
/// Unit tests for the built-in global <see cref="GooglePlacesAddressLookupProvider"/>
/// (Places API (New): autocomplete, place details mapping across UK/US/EU/business addresses,
/// sessionToken forwarding, field masks, placeId validation, and API key non-leakage).
/// </summary>
public class GooglePlacesAddressLookupProviderTests
{
    private const string TestApiKey = "AIzaSyTestSecretKey_DoNotLeak_999";

    [Fact]
    public async Task Metadata_AndConfigurationFields_DescribeGlobalGooglePlacesProvider()
    {
        var provider = await CreateConfiguredProviderAsync(new Dictionary<string, string>
        {
            ["apiKey"] = TestApiKey
        });

        provider.Metadata.Alias.ShouldBe("google-places");
        provider.Metadata.DisplayName.ShouldBe("Google Places");
        provider.Metadata.RequiresApiCredentials.ShouldBeTrue();
        provider.Metadata.SupportedCountries.ShouldBeNull(); // Global when allowedCountries blank
        provider.Metadata.IconSvg.ShouldNotBeNullOrWhiteSpace();

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();
        fields.ShouldContain(f => f.Key == "apiKey" && f.IsRequired && f.IsSensitive);
        fields.ShouldContain(f => f.Key == "language" && !f.IsRequired);
        fields.ShouldContain(f => f.Key == "allowedCountries" && !f.IsRequired);
        fields.ShouldContain(f => f.Key == "restrictToAddresses" && !f.IsRequired);
    }

    [Fact]
    public async Task Metadata_SupportedCountries_ParsesAllowedCountriesList()
    {
        var provider = await CreateConfiguredProviderAsync(new Dictionary<string, string>
        {
            ["apiKey"] = TestApiKey,
            ["allowedCountries"] = "gb, US; ca, invalid, GB"
        });

        provider.Metadata.SupportedCountries.ShouldNotBeNull();
        provider.Metadata.SupportedCountries!.ShouldBe(["GB", "US", "CA"]);
    }

    [Fact]
    public async Task GetSuggestionsAsync_SendsRequiredHeadersFieldMaskSessionTokenRegionAndPrimaryTypes()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        var responseJson = """
            {
              "suggestions": [
                {
                  "placePrediction": {
                    "placeId": "ChIJ2eUgeAK6j4ARbn5u_wAGqWA",
                    "text": { "text": "1600 Amphitheatre Parkway, Mountain View, CA, USA" },
                    "structuredFormat": {
                      "mainText": { "text": "1600 Amphitheatre Parkway" },
                      "secondaryText": { "text": "Mountain View, CA, USA" }
                    }
                  }
                },
                {
                  "placePrediction": {
                    "placeId": "ChIJFallbackTextOnly",
                    "text": { "text": "Fallback Label Only" }
                  }
                }
              ]
            }
            """;

        var provider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string>
            {
                ["apiKey"] = TestApiKey,
                ["language"] = "en-GB",
                ["restrictToAddresses"] = "true"
            },
            async (req, ct) =>
            {
                capturedRequest = req;
                capturedBody = await req.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                };
            });

        var result = await provider.GetSuggestionsAsync(new AddressLookupSuggestionsRequest
        {
            Query = "1600 Amphitheatre",
            CountryCode = "US",
            SessionId = "sess-token-123",
            Limit = 1
        });

        result.Success.ShouldBeTrue();
        var suggestionsList = result.Suggestions.ToList();
        suggestionsList.Count.ShouldBe(1);
        suggestionsList[0].Id.ShouldBe("ChIJ2eUgeAK6j4ARbn5u_wAGqWA");
        suggestionsList[0].Label.ShouldBe("1600 Amphitheatre Parkway");
        suggestionsList[0].Description.ShouldBe("Mountain View, CA, USA");

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://places.googleapis.com/v1/places:autocomplete");
        capturedRequest.Headers.GetValues("X-Goog-Api-Key").Single().ShouldBe(TestApiKey);
        capturedRequest.Headers.GetValues("X-Goog-FieldMask").Single().ShouldContain("suggestions.placePrediction.placeId");

        capturedBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("input").GetString().ShouldBe("1600 Amphitheatre");
        doc.RootElement.GetProperty("sessionToken").GetString().ShouldBe("sess-token-123");
        doc.RootElement.GetProperty("languageCode").GetString().ShouldBe("en-GB");
        doc.RootElement.GetProperty("includedRegionCodes")[0].GetString().ShouldBe("us");
        doc.RootElement.GetProperty("includedPrimaryTypes").GetArrayLength().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task GetAddressAsync_MapsUkUsEuAndBusinessAddressesAccurately()
    {
        // 1. UK address (postal_town + administrative_area_level_2 county, no RegionCode)
        var ukJson = """
            {
              "id": "ChIJUK1",
              "formattedAddress": "10 Downing Street, London SW1A 2AA, UK",
              "types": ["street_address"],
              "addressComponents": [
                { "longText": "10", "shortText": "10", "types": ["street_number"] },
                { "longText": "Downing Street", "shortText": "Downing St", "types": ["route"] },
                { "longText": "London", "shortText": "London", "types": ["postal_town"] },
                { "longText": "Greater London", "shortText": "Greater London", "types": ["administrative_area_level_2"] },
                { "longText": "England", "shortText": "England", "types": ["administrative_area_level_1"] },
                { "longText": "SW1A 2AA", "shortText": "SW1A 2AA", "types": ["postal_code"] },
                { "longText": "United Kingdom", "shortText": "GB", "types": ["country"] }
              ]
            }
            """;

        HttpRequestMessage? ukRequest = null;
        var ukProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey, ["language"] = "en" },
            (req, _) =>
            {
                ukRequest = req;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ukJson, Encoding.UTF8, "application/json")
                });
            });

        var ukResult = await ukProvider.GetAddressAsync(new AddressLookupResolveRequest
        {
            Id = "ChIJUK1",
            SessionId = "sess-uk"
        });

        ukResult.Success.ShouldBeTrue();
        ukResult.Address.ShouldNotBeNull();
        ukResult.Address!.AddressOne.ShouldBe("10 Downing Street");
        ukResult.Address.TownCity.ShouldBe("London");
        ukResult.Address.CountyState.ShouldBe("Greater London");
        ukResult.Address.RegionCode.ShouldBeNull();
        ukResult.Address.PostalCode.ShouldBe("SW1A 2AA");
        ukResult.Address.CountryCode.ShouldBe("GB");
        ukResult.Address.Company.ShouldBeNull();
        ukRequest!.RequestUri!.ToString().ShouldBe("https://places.googleapis.com/v1/places/ChIJUK1?sessionToken=sess-uk&languageCode=en");

        // 2. US business address (Company populated, RegionCode = CA, ZIP+4 combined, Apt in AddressTwo)
        var usJson = """
            {
              "id": "ChIJUS1",
              "formattedAddress": "1600 Amphitheatre Pkwy, Suite 200, Mountain View, CA 94043-1351, USA",
              "displayName": { "text": "Googleplex" },
              "types": ["establishment", "point_of_interest"],
              "addressComponents": [
                { "longText": "1600", "shortText": "1600", "types": ["street_number"] },
                { "longText": "Amphitheatre Parkway", "shortText": "Amphitheatre Pkwy", "types": ["route"] },
                { "longText": "Suite 200", "shortText": "Suite 200", "types": ["subpremise"] },
                { "longText": "Mountain View", "shortText": "Mountain View", "types": ["locality"] },
                { "longText": "California", "shortText": "CA", "types": ["administrative_area_level_1"] },
                { "longText": "94043", "shortText": "94043", "types": ["postal_code"] },
                { "longText": "1351", "shortText": "1351", "types": ["postal_code_suffix"] },
                { "longText": "United States", "shortText": "US", "types": ["country"] }
              ]
            }
            """;

        var usProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey },
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(usJson, Encoding.UTF8, "application/json")
            }));

        var usResult = await usProvider.GetAddressAsync(new AddressLookupResolveRequest { Id = "ChIJUS1" });
        usResult.Success.ShouldBeTrue();
        usResult.Address!.Company.ShouldBe("Googleplex");
        usResult.Address.AddressOne.ShouldBe("1600 Amphitheatre Parkway");
        usResult.Address.AddressTwo.ShouldBe("Suite 200");
        usResult.Address.TownCity.ShouldBe("Mountain View");
        usResult.Address.CountyState.ShouldBe("California");
        usResult.Address.RegionCode.ShouldBe("CA");
        usResult.Address.PostalCode.ShouldBe("94043-1351");
        usResult.Address.CountryCode.ShouldBe("US");

        // 3. EU street-before-number ordering (Germany: "Friedrichstraße 43")
        var deJson = """
            {
              "id": "ChIJDE1",
              "formattedAddress": "Friedrichstraße 43, 10969 Berlin, Germany",
              "types": ["street_address"],
              "addressComponents": [
                { "longText": "43", "shortText": "43", "types": ["street_number"] },
                { "longText": "Friedrichstraße", "shortText": "Friedrichstraße", "types": ["route"] },
                { "longText": "Berlin", "shortText": "Berlin", "types": ["locality"] },
                { "longText": "Berlin", "shortText": "BE", "types": ["administrative_area_level_1"] },
                { "longText": "10969", "shortText": "10969", "types": ["postal_code"] },
                { "longText": "Germany", "shortText": "DE", "types": ["country"] }
              ]
            }
            """;

        var deProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey },
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deJson, Encoding.UTF8, "application/json")
            }));

        var deResult = await deProvider.GetAddressAsync(new AddressLookupResolveRequest { Id = "ChIJDE1" });
        deResult.Success.ShouldBeTrue();
        deResult.Address!.AddressOne.ShouldBe("Friedrichstraße 43");
        deResult.Address.TownCity.ShouldBe("Berlin");
        deResult.Address.CountryCode.ShouldBe("DE");
    }

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("places/abc")]
    [InlineData("abc\\def")]
    [InlineData("abc?key=leak")]
    [InlineData("abc#frag")]
    [InlineData("abc def")]
    public async Task GetAddressAsync_RejectsPathTraversalAndMalformedPlaceIds(string maliciousPlaceId)
    {
        var httpCalled = false;
        var provider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey },
            (_, _) =>
            {
                httpCalled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });

        var result = await provider.GetAddressAsync(new AddressLookupResolveRequest { Id = maliciousPlaceId });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("Invalid address identifier.");
        httpCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateConfigurationAsync_AndErrorPaths_NeverLeakApiKey()
    {
        var loggedMessages = new List<string>();
        var loggerMock = new Mock<ILogger<GooglePlacesAddressLookupProvider>>();
        loggerMock
            .Setup(l => l.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(invocation =>
            {
                var state = invocation.Arguments[2];
                loggedMessages.Add(state?.ToString() ?? string.Empty);
            }));

        // 1. Missing API key
        var unconfigured = await CreateConfiguredProviderAsync(new Dictionary<string, string>(), logger: loggerMock.Object);
        var missingRes = await unconfigured.ValidateConfigurationAsync();
        missingRes.IsValid.ShouldBeFalse();
        missingRes.ErrorMessage.ShouldNotBeNull();
        missingRes.ErrorMessage!.ShouldNotContain(TestApiKey);

        // 2. HTTP 403 error from Google Places
        var forbiddenProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey },
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":{"code":403,"message":"API key not valid."}}""", Encoding.UTF8, "application/json")
            }),
            loggerMock.Object);

        var valFail = await forbiddenProvider.ValidateConfigurationAsync();
        valFail.IsValid.ShouldBeFalse();
        valFail.ErrorMessage.ShouldNotBeNull();
        valFail.ErrorMessage!.ShouldContain("403");
        valFail.ErrorMessage.ShouldNotContain(TestApiKey);

        var suggestFail = await forbiddenProvider.GetSuggestionsAsync(new AddressLookupSuggestionsRequest { Query = "10 Downing" });
        suggestFail.Success.ShouldBeFalse();
        suggestFail.ErrorMessage.ShouldNotBeNull();
        suggestFail.ErrorMessage!.ShouldNotContain(TestApiKey);

        // 3. Timeout handling
        var timeoutProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey },
            (_, _) => throw new TaskCanceledException("Simulated HTTP timeout"),
            loggerMock.Object);

        var timeoutRes = await timeoutProvider.GetSuggestionsAsync(new AddressLookupSuggestionsRequest { Query = "10 Downing" });
        timeoutRes.Success.ShouldBeFalse();
        timeoutRes.ErrorMessage.ShouldNotBeNull();
        timeoutRes.ErrorMessage!.ShouldContain("timed out");
        timeoutRes.ErrorMessage.ShouldNotContain(TestApiKey);

        // 4. Valid configuration
        var okProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey, ["language"] = "fr" },
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"suggestions":[]}""", Encoding.UTF8, "application/json")
            }),
            loggerMock.Object);

        var valOk = await okProvider.ValidateConfigurationAsync();
        valOk.IsValid.ShouldBeTrue();
        valOk.Details.ShouldNotBeNull();
        valOk.Details!["Provider"].ShouldBe("Google Places API (New)");
        valOk.Details["Language"].ShouldBe("fr");

        loggedMessages.ShouldAllBe(m => !m.Contains(TestApiKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllowedCountries_EnforcedOnAutocompleteAndResolve_AndUkPrefersPostalTownOverLocality()
    {
        var httpCalls = 0;
        var usAddressJson = """
            {
              "id": "ChIJUSOnly",
              "formattedAddress": "1 Infinite Loop, Cupertino, CA 95014, USA",
              "types": ["street_address"],
              "addressComponents": [
                { "longText": "1", "shortText": "1", "types": ["street_number"] },
                { "longText": "Infinite Loop", "shortText": "Infinite Loop", "types": ["route"] },
                { "longText": "Cupertino", "shortText": "Cupertino", "types": ["locality"] },
                { "longText": "California", "shortText": "CA", "types": ["administrative_area_level_1"] },
                { "longText": "95014", "shortText": "95014", "types": ["postal_code"] },
                { "longText": "United States", "shortText": "US", "types": ["country"] }
              ]
            }
            """;

        var gbOnlyProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string>
            {
                ["apiKey"] = TestApiKey,
                ["allowedCountries"] = "GB"
            },
            (_, _) =>
            {
                httpCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(usAddressJson, Encoding.UTF8, "application/json")
                });
            });

        // Autocomplete for disallowed country short-circuits without calling Google
        var suggestDisallowed = await gbOnlyProvider.GetSuggestionsAsync(new AddressLookupSuggestionsRequest
        {
            Query = "1 Infinite Loop",
            CountryCode = "US"
        });
        suggestDisallowed.Success.ShouldBeTrue();
        suggestDisallowed.Suggestions.ShouldBeEmpty();
        httpCalls.ShouldBe(0);

        // Resolving a US placeId on a GB-only provider rejects the resolved address
        var resolveDisallowed = await gbOnlyProvider.GetAddressAsync(new AddressLookupResolveRequest
        {
            Id = "ChIJUSOnly"
        });
        resolveDisallowed.Success.ShouldBeFalse();
        httpCalls.ShouldBe(1);

        // UK rural address with both locality (village) and postal_town (post town): TownCity = postal_town, AddressTwo = village
        var ukRuralJson = """
            {
              "id": "ChIJUKRural",
              "formattedAddress": "5 Church Lane, Cumnor, Oxford OX2 9QF, UK",
              "types": ["street_address"],
              "addressComponents": [
                { "longText": "5", "shortText": "5", "types": ["street_number"] },
                { "longText": "Church Lane", "shortText": "Church Ln", "types": ["route"] },
                { "longText": "Cumnor", "shortText": "Cumnor", "types": ["locality"] },
                { "longText": "Oxford", "shortText": "Oxford", "types": ["postal_town"] },
                { "longText": "Oxfordshire", "shortText": "Oxfordshire", "types": ["administrative_area_level_2"] },
                { "longText": "OX2 9QF", "shortText": "OX2 9QF", "types": ["postal_code"] },
                { "longText": "United Kingdom", "shortText": "GB", "types": ["country"] }
              ]
            }
            """;
        var ukProvider = await CreateConfiguredProviderAsync(
            new Dictionary<string, string> { ["apiKey"] = TestApiKey },
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ukRuralJson, Encoding.UTF8, "application/json")
            }));

        var ruralRes = await ukProvider.GetAddressAsync(new AddressLookupResolveRequest { Id = "ChIJUKRural" });
        ruralRes.Success.ShouldBeTrue();
        ruralRes.Address!.TownCity.ShouldBe("Oxford");
        ruralRes.Address.AddressTwo.ShouldBe("Cumnor");
    }

    private static async Task<GooglePlacesAddressLookupProvider> CreateConfiguredProviderAsync(
        IDictionary<string, string> settings,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? handler = null,
        ILogger<GooglePlacesAddressLookupProvider>? logger = null)
    {
        var httpHandler = new StubHttpMessageHandler(
            handler ?? ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            })));
        var httpClient = new HttpClient(httpHandler);

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("AddressLookup")).Returns(httpClient);

        var provider = new GooglePlacesAddressLookupProvider(
            factoryMock.Object,
            logger ?? Mock.Of<ILogger<GooglePlacesAddressLookupProvider>>());

        if (settings.Count > 0)
        {
            await provider.ConfigureAsync(new AddressLookupProviderConfiguration(settings));
        }

        return provider;
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => sendAsync(request, cancellationToken);
    }
}
