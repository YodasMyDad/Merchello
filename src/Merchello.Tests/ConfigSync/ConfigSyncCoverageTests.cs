using System.Collections;
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Email.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>
/// Every setting of an entity that ConfigSync covers either arrives on the target, or is in <see cref="LeftOut"/> with the
/// reason. A new setting makes this test fail until somebody decides which of the two it is.
/// </summary>
[Collection("Integration Tests")]
public class ConfigSyncCoverageTests : IClassFixture<ServiceTestFixture>
{
    private const string Date = "Date of the row, not a setting.";
    private const string Id = "Says to which row or store something belongs. The target has its own.";
    private const string Contact = "Contact details of one site, and personal data.";
    private const string Structure = "Which stores, users, products and warehouses a site has is not configuration that can be copied.";
    private const string Setup = "Progress of the setup guide on one site.";
    private const string Runtime = "Counted while the site runs.";
    private const string Navigation = "Navigation to a row that is not part of this setting.";
    private const string SiteAddress = "Address of one site.";
    private const string SiteIdentity = "What shoppers see of one site. A test site must never rename a live shop.";
    private const string SiteAccess = "Decides who gets access to one site. A test site must never open a live shop to others.";

    private static readonly Dictionary<string, string> LeftOut = new()
    {
        ["MerchelloStore.Id"] = Id,
        ["MerchelloStore.IsDefault"] = Structure,
        ["MerchelloStore.IsActive"] = Structure,
        ["MerchelloStore.SortOrder"] = Structure,
        ["MerchelloStore.RestrictCatalogToAssignedProducts"] = Structure,
        ["MerchelloStore.RestrictWarehousesToAssigned"] = Structure,
        ["MerchelloStore.AllowedUserGroupKeys"] = Structure,
        ["MerchelloStore.DefaultWarehouseId"] = Structure,
        ["MerchelloStore.Domains"] = Structure,
        ["MerchelloStore.StoreProducts"] = Structure,
        ["MerchelloStore.StoreWarehouses"] = Structure,
        ["MerchelloStore.SetupCompleted"] = Setup,
        ["MerchelloStore.SetupCompletedUtc"] = Setup,
        ["MerchelloStore.GettingStartedDismissed"] = Setup,
        ["MerchelloStore.StoreEmail"] = Contact,
        ["MerchelloStore.StorePhone"] = Contact,
        ["MerchelloStore.StoreAddress"] = Contact,
        ["MerchelloStore.StoreWebsiteUrl"] = SiteAddress,
        ["MerchelloStore.OrderStatusSigningSecret"] = "Secret.",
        ["MerchelloStore.Mcp"] = SiteAccess,
        ["MerchelloStore.Ucp"] = SiteAccess,
        ["MerchelloStore.StoreName"] = SiteIdentity,
        ["MerchelloStore.StoreLogoMediaKey"] = SiteIdentity,
        ["MerchelloStore.DateCreatedUtc"] = Date,
        ["MerchelloStore.DateUpdatedUtc"] = Date,
        ["MerchelloStore.StoreKey"] = "Says for which store the file is. It never renames a store.",
        ["MerchelloStoreEmailSettings.DefaultFromAddress"] = Contact,
        ["MerchelloStoreEmailSettings.DefaultFromName"] = Contact,
        ["MerchelloStoreEmailSettings.DefaultReplyToAddress"] = Contact,
        ["TaxGroup.Products"] = Navigation,
        ["TaxGroup.DateCreated"] = Date,
        ["TaxGroup.DateUpdated"] = Date,
        ["TaxGroupRate.TaxGroup"] = Navigation,
        ["TaxGroupRate.TaxGroupId"] = Id,
        ["TaxGroupRate.DateCreated"] = Date,
        ["TaxGroupRate.DateUpdated"] = Date,
        ["Market.StoreId"] = Id,
        ["Market.DateCreatedUtc"] = Date,
        ["Market.DateUpdatedUtc"] = Date,
        ["MarketCountry.Market"] = Navigation,
        ["MarketCountry.MarketId"] = Id,
        ["CustomOrderStatus.StoreId"] = Id,
        ["CustomOrderStatus.DateCreated"] = Date,
        ["CustomOrderStatus.DateUpdated"] = Date,
        ["DocumentTemplate.StoreId"] = Id,
        ["DocumentTemplate.DateCreated"] = Date,
        ["DocumentTemplate.DateUpdated"] = Date,
        ["EmailConfiguration.StoreId"] = Id,
        ["EmailConfiguration.DateCreated"] = Date,
        ["EmailConfiguration.DateModified"] = Date,
        ["EmailConfiguration.TotalSent"] = Runtime,
        ["EmailConfiguration.TotalFailed"] = Runtime,
        ["EmailConfiguration.LastSentUtc"] = Runtime,
        ["EmailConfiguration.ExtendedData"] = "Data of packages and custom code. No screen changes it.",
        ["ReturnReason.StoreId"] = Id,
        ["ReturnReason.DateCreated"] = Date
    };

    private readonly ServiceTestFixture _fixture;

    public ConfigSyncCoverageTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task EverySetting_ArrivesOnTheTarget_OrIsLeftOutForAReason()
    {
        var source = new object[]
        {
            Fill<MerchelloStore>(), Fill<TaxGroup>(), Fill<Market>(), Fill<CustomOrderStatus>(),
            Fill<DocumentTemplate>(), Fill<EmailConfiguration>(), Fill<ReturnReason>()
        };
        var snapshot = new StoreConfigSnapshotDto
        {
            StoreSettings = ConfigSyncMapper.ToDto((MerchelloStore)source[0]),
            TaxGroups = [ConfigSyncMapper.ToDto((TaxGroup)source[1])],
            Markets = [ConfigSyncMapper.ToDto((Market)source[2])],
            CustomOrderStatuses = [ConfigSyncMapper.ToDto((CustomOrderStatus)source[3])],
            DocumentTemplates = [ConfigSyncMapper.ToDto((DocumentTemplate)source[4])],
            EmailTemplates = [ConfigSyncMapper.ToDto((EmailConfiguration)source[5])],
            ReturnReasons = [ConfigSyncMapper.ToDto((ReturnReason)source[6])]
        };
        snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(JsonSerializer.Serialize(snapshot))!;

        // The target has the same rows with the default values, so that an update has to carry everything as well.
        await using (var db = _fixture.CreateDbContext())
        {
            var store = new MerchelloStore { StoreKey = "default", IsDefault = true, StoreCurrencyCode = "USD" };
            db.Add(store);
            db.Add(new TaxGroup { Id = ((TaxGroup)source[1]).Id, Name = "Old" });
            db.Add(new Market { Id = ((Market)source[2]).Id, StoreId = store.Id, Name = "Old", Alias = "old" });
            db.Add(new CustomOrderStatus { Id = ((CustomOrderStatus)source[3]).Id, StoreId = store.Id, Name = "Old", Alias = "old" });
            db.Add(new DocumentTemplate { Id = ((DocumentTemplate)source[4]).Id, StoreId = store.Id, Name = "Old", Alias = "old" });
            db.Add(new EmailConfiguration { Id = ((EmailConfiguration)source[5]).Id, StoreId = store.Id, Name = "Old", Topic = "old" });
            db.Add(new ReturnReason { Id = ((ReturnReason)source[6]).Id, StoreId = store.Id, Name = "Old" });
            await db.SaveChangesAsync();
        }

        await ImportAsync(snapshot);
        await ShouldHaveArrivedAsync(source, "update");

        await using (var db = _fixture.CreateDbContext())
        {
            db.RemoveRange(await db.TaxGroups.ToListAsync());
            db.RemoveRange(await db.Markets.ToListAsync());
            db.RemoveRange(await db.CustomOrderStatuses.ToListAsync());
            db.RemoveRange(await db.DocumentTemplates.ToListAsync());
            db.RemoveRange(await db.EmailConfigurations.ToListAsync());
            db.RemoveRange(await db.ReturnReasons.ToListAsync());
            await db.SaveChangesAsync();
        }

        await ImportAsync(snapshot);
        await ShouldHaveArrivedAsync(source, "create");
    }

    [Fact]
    public void LeftOut_HasNoSettingThatDoesNotExist_AndAlwaysAReason()
    {
        var types = new[]
        {
            typeof(MerchelloStore), typeof(MerchelloStoreEmailSettings), typeof(TaxGroup), typeof(TaxGroupRate),
            typeof(Market), typeof(MarketCountry), typeof(CustomOrderStatus), typeof(DocumentTemplate), typeof(EmailConfiguration), typeof(ReturnReason)
        };

        LeftOut.Keys.Except(types.SelectMany(t => t.GetProperties().Select(p => $"{t.Name}.{p.Name}"))).ShouldBeEmpty();
        LeftOut.Values.ShouldAllBe(reason => !string.IsNullOrWhiteSpace(reason));
    }

    private async Task ImportAsync(StoreConfigSnapshotDto snapshot)
    {
        using var scope = _fixture.CreateScope();
        var result = await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider)
            .ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, DryRun = false });
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
    }

    private async Task ShouldHaveArrivedAsync(object[] source, string action)
    {
        await using var db = _fixture.CreateDbContext();
        var target = new object[]
        {
            await db.MerchelloStores.SingleAsync(), await db.TaxGroups.Include(x => x.Rates).SingleAsync(),
            await db.Markets.Include(x => x.Countries).SingleAsync(), await db.CustomOrderStatuses.SingleAsync(),
            await db.DocumentTemplates.SingleAsync(), await db.EmailConfigurations.SingleAsync(), await db.ReturnReasons.SingleAsync()
        };
        var lost = new List<string>();
        for (var i = 0; i < source.Length; i++)
        {
            Compare(source[i], target[i], source[i].GetType().Name, lost);
        }

        lost.ShouldBeEmpty($"These settings do not arrive on {action}. Add them to ConfigSync, or to LeftOut with the reason.");
    }

    private static void Compare(object? source, object? target, string path, List<string> lost)
    {
        if (source == null || target == null || IsValue(source.GetType()))
        {
            if (!Equals(source, target))
            {
                lost.Add($"{path}: {source} became {target}");
            }
        }
        else if (source is IEnumerable sourceItems)
        {
            var expected = sourceItems.Cast<object?>().ToList();
            var actual = ((IEnumerable)target).Cast<object?>().ToList();
            if (expected.Count != actual.Count)
            {
                lost.Add($"{path}: {expected.Count} items became {actual.Count}");
                return;
            }

            for (var i = 0; i < expected.Count; i++)
            {
                Compare(expected[i], actual[i], path, lost);
            }
        }
        else
        {
            foreach (var property in GetSettings(source.GetType()))
            {
                Compare(property.GetValue(source), property.GetValue(target), $"{path}.{property.Name}", lost);
            }
        }
    }

    /// <summary>Creates an object whose settings all differ from their default.</summary>
    private static T Fill<T>() where T : new() => (T)Fill(typeof(T));

    private static object Fill(Type type)
    {
        var instance = Activator.CreateInstance(type)!;
        foreach (var property in GetSettings(type))
        {
            var value = GetSample(property, property.GetValue(instance));
            value.ShouldNotBe(property.GetValue(instance), $"{type.Name}.{property.Name} needs a sample that is not its default.");
            property.SetValue(instance, value);
        }

        return instance;
    }

    private static object GetSample(PropertyInfo property, object? current)
    {
        var name = property.Name;
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        if (type == typeof(string))
        {
            return name switch
            {
                _ when name.Contains("Color", StringComparison.Ordinal) => "#123456",
                _ when name.EndsWith("FontFamily", StringComparison.Ordinal) => "Georgia",
                "Url" => "https://social.example/shop",
                "ViewPath" => "~/Views/Merchello/Export/Sample.cshtml",
                "TemplatePath" => "Sample.cshtml",
                _ when name.EndsWith("Url", StringComparison.Ordinal) => "/sample",
                _ when name.Contains("Currency", StringComparison.Ordinal) => "EUR",
                _ when name.Contains("Country", StringComparison.Ordinal) => "DE",
                "RegionCode" => "BY",
                "DefaultCulture" => "de-DE",
                "InvoiceNumberPrefix" => "R-",
                _ => $"sample-{name.ToLowerInvariant()}"
            };
        }

        return type switch
        {
            _ when type == typeof(bool) => current is not true,
            // The highest value that is allowed is also the default.
            _ when type == typeof(int) => name == nameof(MerchelloStoreAbandonedCheckoutSettings.MaxRecoveryEmails) ? 2 : (current is int number ? number : 40) + 1,
            _ when type == typeof(double) => (double)current! + 1,
            _ when type == typeof(decimal) => (decimal)current! + 1.5m,
            _ when type == typeof(Guid) => Guid.NewGuid(),
            _ when type == typeof(DocumentOutputFormat) => DocumentOutputFormat.Xml,
            _ when type.IsEnum => Enum.GetValues(type).Cast<object>().Last(value => !value.Equals(current)),
            _ when GetItemType(type) is { } item => FillList(item),
            _ => Fill(type)
        };
    }

    private static object FillList(Type item)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(item))!;
        list.Add(item == typeof(string) ? "sample-item" : Fill(item));
        return list;
    }

    private static Type? GetItemType(Type type) =>
        type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type) ? type.GetGenericArguments().Single() : null;

    private static bool IsValue(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid);

    private static IEnumerable<PropertyInfo> GetSettings(Type type) => type
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.GetSetMethod() != null && p.GetCustomAttribute<NotMappedAttribute>() == null)
        .Where(p => !LeftOut.ContainsKey($"{type.Name}.{p.Name}"));
}
