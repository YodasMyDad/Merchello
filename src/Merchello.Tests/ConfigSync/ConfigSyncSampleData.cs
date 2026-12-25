using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.ConfigSync;

/// <summary>
/// Random but valid configuration, always the same for a seed. The files in <c>Released-2.14.2/samples</c> are exports of it by
/// release 2.14.2, so do not change what a seed gives.
/// </summary>
internal static class ConfigSyncSampleData
{
    private static readonly string[] Countries = ["DE", "FR", "GB", "US", "CA", "IT", "ES", "NL", "SE", "PL", "JP", "AU"];
    private static readonly string[] Regions = ["BY", "ON", "CA", "NY", "QC", "NSW"];

    private static uint Hash(string key) => BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static int Pick(string key, int n) => (int)(Hash(key) % (uint)n);
    public static Guid Id(string key) => new(MD5.HashData(Encoding.UTF8.GetBytes(key)));

    public static async Task SeedAsync(MerchelloDbContext db, int seed, string storeKey = "default", bool idsFromSeed = true, string? idSalt = null)
    {
        var s = $"{seed}";
        var salt = idSalt ?? s;
        var store = Fill<MerchelloStore>(s + "/store");
        store.Id = Id(salt + "store"); store.StoreKey = storeKey; store.IsDefault = true; store.IsActive = true;
        store.AllowedUserGroupKeys = []; store.DefaultWarehouseId = null;
        store.OrderStatusSigningSecret = "SECRET-" + s;
        // Self service needs one way to resolve a return.
        store.Returns.AllowRefundResolution = true;
        db.Add(store);
        for (var g = 0; g < 4; g++)
        {
            var group = Fill<TaxGroup>($"{s}/tax{g}");
            group.Id = Id($"{salt}tax{g}"); group.Name = $"Tax {g}"; group.Rates = []; group.Products = [];
            db.Add(group);
            var used = new HashSet<string>();
            for (var r = 0; r < Pick($"{s}/tax{g}/n", 6); r++)
            {
                var rate = Fill<TaxGroupRate>($"{s}/tax{g}/r{r}");
                rate.Id = Id($"{salt}tax{g}r{r}"); rate.TaxGroupId = group.Id; rate.TaxGroup = null!;
                if (used.Add($"{rate.CountryCode}|{rate.RegionCode}")) db.Add(rate);
            }
        }

        var defaultMarket = Pick(s + "/default", 5);
        for (var m = 0; m < 4; m++)
        {
            var market = Fill<Market>($"{s}/m{m}");
            market.Id = Id($"{salt}m{m}"); market.StoreId = store.Id; market.Alias = $"market-{m}"; market.IsDefault = m == defaultMarket; market.Countries = [];
            db.Add(market);
            foreach (var c in Countries.Where(c => Pick($"{s}/m{m}/{c}", 4) == 0)) db.Add(new MarketCountry { MarketId = market.Id, CountryCode = c });
        }

        for (var i = 0; i < 4; i++)
        {
            var status = Fill<CustomOrderStatus>($"{s}/st{i}");
            status.Id = Id($"{salt}st{i}"); status.StoreId = store.Id; status.Alias = $"status-{i}"; db.Add(status);

            var doc = Fill<DocumentTemplate>($"{s}/d{i}");
            doc.Id = Id($"{salt}d{i}"); doc.StoreId = store.Id; doc.Alias = $"doc-{i}"; doc.IsDefault = i == 0;
            doc.TemplateType = i % 2 == 0 ? DocumentTemplateType.Print : DocumentTemplateType.Export;
            doc.OutputFormat = i % 2 == 0 ? DocumentOutputFormat.Html : DocumentOutputFormat.Json;
            doc.ViewPath = i % 2 == 0 ? "~/Views/Merchello/Print/A.cshtml" : null;
            db.Add(doc);

            var email = Fill<EmailConfiguration>($"{s}/e{i}");
            email.Id = Id($"{salt}e{i}"); email.StoreId = store.Id; email.Name = $"Email {i}"; email.Topic = "order.created"; email.TemplatePath = "Order.cshtml";
            email.ExtendedData = [];
            db.Add(email);

            var reason = Fill<ReturnReason>($"{s}/rr{i}");
            reason.Id = Id($"{salt}rr{i}"); reason.StoreId = store.Id; reason.Name = $"Reason {i}"; db.Add(reason);
        }

        await db.SaveChangesAsync();
    }

    public static T Fill<T>(string key) where T : new() => (T)Fill(typeof(T), key);

    private static object Fill(Type type, string key)
    {
        var o = Activator.CreateInstance(type)!;
        foreach (var p in type.GetProperties().Where(p => p.GetSetMethod() != null && p.GetIndexParameters().Length == 0))
        {
            var k = $"{key}.{p.Name}";
            var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            var nullable = Nullable.GetUnderlyingType(p.PropertyType) != null ||
                           new NullabilityInfoContext().Create(p).WriteState == NullabilityState.Nullable;
            if (nullable && Pick(k + "?", 3) == 0) { p.SetValue(o, null); continue; }
            var current = p.GetValue(o);
            if (t == typeof(string)) p.SetValue(o, Text(p.Name, k));
            else if (t == typeof(bool)) p.SetValue(o, Pick(k, 2) == 0);
            else if (t == typeof(int))
            {
                var d = current is int x && x > 0 ? x : 10;
                p.SetValue(o, p.Name is "MaxRecoveryEmails" ? Pick(k, 4) : p.Name is "SortOrder" ? Pick(k, 4) : p.Name is "MaxPhotosPerReview" ? Pick(k, 10) : d + Pick(k, 5));
            }
            else if (t == typeof(double)) p.SetValue(o, 1.5 + Pick(k, 20));
            else if (t == typeof(decimal)) p.SetValue(o, Pick(k, 2500) / 100m);
            else if (t == typeof(Guid)) p.SetValue(o, Id(k));
            else if (t.IsEnum) { var v = Enum.GetValues(t); p.SetValue(o, v.GetValue(Pick(k, v.Length))); }
            else if (t == typeof(List<string>)) p.SetValue(o, p.Name == "AllowedAgents" ? new List<string> { "https://agent.example/" + Pick(k, 9) } : p.Name is "AllowedScopes" ? new List<string>() : new List<string> { "att-" + Pick(k, 9), "att-x" });
            else if (t == typeof(List<EmailSocialLink>)) p.SetValue(o, new List<EmailSocialLink> { new() { Platform = "x", Label = Pick(k, 2) == 0 ? null : "L", Url = "https://social.example/" + Pick(k, 99) } });
            else if (t == typeof(DateTime) || typeof(IEnumerable).IsAssignableFrom(t) || t.Namespace?.EndsWith("Accounting.Models") == true && t.Name is "TaxGroup") { }
            else if (t.IsClass && t.Namespace?.StartsWith("Merchello.Core") == true && t.Name is not ("Market" or "TaxGroup" or "MerchelloStore")) p.SetValue(o, Fill(t, k));
        }

        return o;
    }

    private static string Text(string name, string k) => name switch
    {
        _ when name.Contains("Color") => "#" + (Hash(k) % 0xFFFFFF).ToString("x6"),
        _ when name.EndsWith("FontFamily") => Pick(k, 2) == 0 ? "Georgia" : "Arial, serif",
        _ when name.EndsWith("Url") => "/page-" + Pick(k, 99),
        _ when name.Contains("Currency") => new[] { "EUR", "GBP", "USD" }[Pick(k, 3)],
        _ when name.Contains("Country") => Countries[Pick(k, Countries.Length)],
        "RegionCode" => Regions[Pick(k, Regions.Length)],
        "DefaultCulture" => "de-DE",
        "InvoiceNumberPrefix" => "R" + Pick(k, 99),
        _ => $"{name} ü \"{Pick(k, 9999)}\""
    };

    /// <summary>Everything that is configuration, as path = value. Independent of the mapper under test.</summary>
    public static async Task<SortedDictionary<string, string>> DumpAsync(MerchelloDbContext db, bool withIds = false)
    {
        var d = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var x in await db.MerchelloStores.AsNoTracking().ToListAsync()) Flatten(x, "store:" + x.StoreKey, d, withIds);
        foreach (var x in await db.TaxGroups.AsNoTracking().ToListAsync()) { x.Rates = []; Flatten(x, "tax:" + x.Name, d, withIds); }
        var groups = await db.TaxGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name);
        foreach (var x in await db.TaxGroupRates.AsNoTracking().ToListAsync()) d[$"tax:{groups[x.TaxGroupId]}/rate:{x.CountryCode}/{x.RegionCode}{(withIds ? x.Id : "")}"] = x.TaxPercentage.ToString("0.####", CultureInfo.InvariantCulture);
        foreach (var x in await db.Markets.AsNoTracking().Include(m => m.Countries).ToListAsync())
        {
            d[$"market:{x.Alias}/countries"] = string.Join(",", x.Countries.Select(c => c.CountryCode).Order(StringComparer.Ordinal));
            x.Countries = []; Flatten(x, "market:" + x.Alias, d, withIds);
        }
        foreach (var x in await db.CustomOrderStatuses.AsNoTracking().ToListAsync()) Flatten(x, "status:" + x.Alias, d, withIds);
        foreach (var x in await db.DocumentTemplates.AsNoTracking().ToListAsync()) Flatten(x, "doc:" + x.Alias, d, withIds);
        foreach (var x in await db.EmailConfigurations.AsNoTracking().ToListAsync()) Flatten(x, "email:" + x.Name, d, withIds);
        foreach (var x in await db.ReturnReasons.AsNoTracking().ToListAsync()) Flatten(x, "reason:" + x.Name, d, withIds);
        return d;
    }

    private static void Flatten(object o, string path, SortedDictionary<string, string> d, bool withIds)
    {
        foreach (var p in o.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0 && p.GetSetMethod() != null))
        {
            if (!withIds && p.Name is "Id" or "StoreId") continue;
            if (p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?)) continue;
            var v = p.GetValue(o); var k = $"{path}.{p.Name}";
            switch (v)
            {
                case null: d[k] = "<null>"; break;
                case decimal m: d[k] = m.ToString("0.####", CultureInfo.InvariantCulture); break;
                case string or bool or int or double or Guid or Enum: d[k] = Convert.ToString(v, CultureInfo.InvariantCulture)!; break;
                case IEnumerable e: d[k] = string.Join(" | ", e.Cast<object>().Select(i => i is string t ? t : string.Join("~", i.GetType().GetProperties().Select(q => q.GetValue(i))))); break;
                default: Flatten(v, k, d, withIds); break;
            }
        }
    }

    public static List<string> Diff(IDictionary<string, string> a, IDictionary<string, string> b) => a.Keys.Union(b.Keys)
        .Where(k => !a.TryGetValue(k, out var x) || !b.TryGetValue(k, out var y) || x != y)
        .Select(k => $"{k}: {(a.TryGetValue(k, out var x) ? x : "-")} => {(b.TryGetValue(k, out var y) ? y : "-")}").Order(StringComparer.Ordinal).ToList();
}
