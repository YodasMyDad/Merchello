using System.Runtime.CompilerServices;
using System.Text.Json;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services.Processors;

public class CustomerDataSyncProcessor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    CustomerFactory customerFactory,
    CustomerAddressFactory customerAddressFactory,
    DataSyncIssueFactory issueFactory,
    DataSyncRunRecordFactory recordFactory,
    ILogger<CustomerDataSyncProcessor> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor
{
    private const int BatchSize = 100;
    private const string ShopifyCustomerIdKey = "Shopify:CustomerId";
    private const string AcceptsSmsKey = "Shopify:AcceptsSmsMarketing";
    private const string AcceptsWhatsAppKey = "Shopify:AcceptsWhatsAppMarketing";
    private const string SynthesizedEmailKey = "DataSync:SynthesizedEmail";

    public DataSyncEntityType EntityType => DataSyncEntityType.Customers;

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var opts = context.Options;
        var enabledFixes = new HashSet<string>(opts.EnabledAutoFixes ?? [], StringComparer.OrdinalIgnoreCase);
        var truncateEnabled = enabledFixes.Contains(DataSyncAutoFixCodes.TruncateMaxLength);

        var mappedRows = context.Document.Rows
            .Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap))
            .ToList();

        var isRestrictedStoreScope = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, ct);

        // Preload lookup indexes for existing non-anonymized customers (by Email and by Shopify:CustomerId)
        Dictionary<string, Guid> emailToCustomerId;
        Dictionary<string, Guid> externalIdToCustomerId;
        HashSet<Guid> currentStoreCustomerIds;
        HashSet<Guid> otherStoreCustomerIds;

        using (var preloadScope = efCoreScopeProvider.CreateScope())
        {
            (emailToCustomerId, externalIdToCustomerId, currentStoreCustomerIds, otherStoreCustomerIds) = await preloadScope.ExecuteWithContextAsync(async db =>
            {
                var existing = await db.Customers.AsNoTracking()
                    .Where(c => !c.IsAnonymized)
                    .Select(c => new { c.Id, c.Email, c.ExtendedData })
                    .ToListAsync(ct);

                var byEmail = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                var byExtId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

                foreach (var c in existing)
                {
                    if (!string.IsNullOrWhiteSpace(c.Email))
                    {
                        byEmail.TryAdd(c.Email.Trim(), c.Id);
                    }

                    if (c.ExtendedData.TryGetValue(ShopifyCustomerIdKey, out var extObj))
                    {
                        var extStr = extObj.UnwrapJsonElement()?.ToString();
                        if (!string.IsNullOrWhiteSpace(extStr))
                        {
                            byExtId.TryAdd(extStr.Trim(), c.Id);
                        }
                    }
                }

                var inCurrentStore = new HashSet<Guid>();
                var inOtherStore = new HashSet<Guid>();
                if (isRestrictedStoreScope && storeContext != null)
                {
                    var scopeFilter = storeContext.GetScopeFilter();
                    var invoicePairs = await db.Invoices.AsNoTracking()
                        .Select(i => new { i.CustomerId, i.StoreId })
                        .Distinct()
                        .ToListAsync(ct);
                    foreach (var pair in invoicePairs)
                    {
                        if (pair.StoreId.MatchesStoreScope(scopeFilter))
                        {
                            inCurrentStore.Add(pair.CustomerId);
                        }
                        else
                        {
                            inOtherStore.Add(pair.CustomerId);
                        }
                    }

                    var runStorePairs = await (
                        from rec in db.DataSyncRunRecords.AsNoTracking()
                        join run in db.DataSyncRuns.AsNoTracking() on rec.RunId equals run.Id
                        where rec.EntityKind == "Customer" && rec.Action == DataSyncRecordAction.Created
                        select new { rec.EntityId, run.StoreId })
                        .Distinct()
                        .ToListAsync(ct);
                    foreach (var pair in runStorePairs)
                    {
                        if (pair.StoreId.MatchesStoreScope(scopeFilter))
                        {
                            inCurrentStore.Add(pair.EntityId);
                        }
                        else
                        {
                            inOtherStore.Add(pair.EntityId);
                        }
                    }
                }

                return (byEmail, byExtId, inCurrentStore, inOtherStore);
            });
            preloadScope.Complete();
        }

        var addressesCreated = 0;

        for (var batchStart = 0; batchStart < mappedRows.Count; batchStart += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = mappedRows.Skip(batchStart).Take(BatchSize).ToList();

            var batchExistingIds = new HashSet<Guid>();
            if (opts.UpdateMode != DataSyncUpdateMode.CreateOnly)
            {
                foreach (var row in batch)
                {
                    var extId = CleanLeadingApostrophe(row.Get("ExternalId"));
                    if (!string.IsNullOrWhiteSpace(extId) && externalIdToCustomerId.TryGetValue(extId, out var byExt))
                    {
                        batchExistingIds.Add(byExt);
                        continue;
                    }

                    var rawEm = row.Get("Email");
                    if (!string.IsNullOrWhiteSpace(rawEm))
                    {
                        var normEm = rawEm.Trim().ToLowerInvariant();
                        if (truncateEnabled)
                        {
                            normEm = DataSyncHelpers.Truncate(normEm, 254)!;
                        }

                        if (emailToCustomerId.TryGetValue(normEm, out var byEm))
                        {
                            batchExistingIds.Add(byEm);
                        }
                    }
                }
            }

            int batchAddresses;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                batchAddresses = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var localAddressesCreated = 0;
                    // Track entities created/loaded within this scope so duplicate rows in the same batch update cleanly
                    var scopeCustomersById = new Dictionary<Guid, Customer>();
                    var scopeAddressHashes = new Dictionary<Guid, HashSet<string>>();

                    if (batchExistingIds.Count > 0)
                    {
                        var existingIdList = batchExistingIds.ToList();
                        var preloadedCustomers = await db.Customers
                            .Where(c => existingIdList.Contains(c.Id))
                            .ToListAsync(ct);
                        foreach (var c in preloadedCustomers)
                        {
                            scopeCustomersById[c.Id] = c;
                        }

                        var preloadedAddresses = await db.CustomerAddresses.AsNoTracking()
                            .Where(a => existingIdList.Contains(a.CustomerId))
                            .Select(a => new { a.CustomerId, a.AddressOne, a.TownCity, a.PostalCode, a.CountryCode })
                            .ToListAsync(ct);
                        foreach (var id in existingIdList)
                        {
                            scopeAddressHashes[id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        }

                        foreach (var a in preloadedAddresses)
                        {
                            scopeAddressHashes[a.CustomerId].Add(BuildAddressHash(a.AddressOne, a.TownCity, a.PostalCode, a.CountryCode));
                        }
                    }

                    foreach (var row in batch)
                    {
                        var externalId = CleanLeadingApostrophe(row.Get("ExternalId"));
                        var firstName = DataSyncHelpers.Truncate(row.Get("FirstName"), 200);
                        var lastName = DataSyncHelpers.Truncate(row.Get("LastName"), 200);
                        var rawEmail = row.Get("Email");
                        var phone = CleanLeadingApostrophe(row.Get("Phone"));
                        if (truncateEnabled)
                        {
                            phone = DataSyncHelpers.Truncate(phone, 50);
                        }

                        var synthesizedEmail = false;
                        if (string.IsNullOrWhiteSpace(rawEmail))
                        {
                            if (opts.MissingEmailPolicy == DataSyncMissingEmailPolicy.SynthesizePlaceholder)
                            {
                                rawEmail = DataSyncHelpers.SynthesizeMissingEmail(externalId, phone, firstName, lastName, row.RowNumber);
                                synthesizedEmail = true;
                            }
                            else
                            {
                                result.ItemsSkipped++;
                                var severity = opts.MissingEmailPolicy == DataSyncMissingEmailPolicy.FlagForReview
                                    ? DataSyncIssueSeverity.Error
                                    : DataSyncIssueSeverity.Warning;
                                result.Issues.Add(issueFactory.Create(
                                    context.Run.Id,
                                    severity,
                                    DataSyncStage.Validation,
                                    "missing_customer_email_skipped",
                                    $"Row {row.RowNumber} skipped because customer email is blank.",
                                    row.RowNumber,
                                    externalId ?? $"Row {row.RowNumber}",
                                    field: "Email"));
                                continue;
                            }
                        }

                        var normalizedEmail = rawEmail.Trim().ToLowerInvariant();
                        if (truncateEnabled)
                        {
                            normalizedEmail = DataSyncHelpers.Truncate(normalizedEmail, 254)!;
                        }

                        if (!synthesizedEmail && !DataSyncHelpers.IsValidEmail(normalizedEmail))
                        {
                            result.ItemsSkipped++;
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Error,
                                DataSyncStage.Validation,
                                "invalid_customer_email",
                                $"Row {row.RowNumber} skipped: invalid customer email address.",
                                row.RowNumber,
                                externalId ?? normalizedEmail,
                                field: "Email",
                                rawValue: normalizedEmail));
                            continue;
                        }

                        // Match existing customer by ExternalId first, then normalized Email
                        Guid? existingId = null;
                        if (!string.IsNullOrWhiteSpace(externalId) && externalIdToCustomerId.TryGetValue(externalId, out var byExt))
                        {
                            existingId = byExt;
                        }
                        else if (emailToCustomerId.TryGetValue(normalizedEmail, out var byEm))
                        {
                            existingId = byEm;
                        }

                        var tags = ParseTags(row.Get("Tags"));
                        var notes = truncateEnabled ? DataSyncHelpers.Truncate(row.Get("Notes"), 2000) : row.Get("Notes");
                        var acceptsEmailRaw = row.GetBool("AcceptsEmailMarketing");
                        var acceptsEmail = acceptsEmailRaw ?? false;
                        var acceptsSms = row.GetBool("AcceptsSmsMarketing");
                        var acceptsWhatsApp = row.GetBool("AcceptsWhatsAppMarketing");
                        var taxExemptRaw = row.GetBool("TaxExempt");
                        var taxExempt = taxExemptRaw ?? false;
                        var taxExemptionNumber = truncateEnabled
                            ? DataSyncHelpers.Truncate(row.Get("TaxExemptionNumber"), 100)
                            : row.Get("TaxExemptionNumber");

                        Customer targetCustomer;
                        if (existingId.HasValue)
                        {
                            if (opts.UpdateMode == DataSyncUpdateMode.CreateOnly)
                            {
                                result.ItemsSkipped++;
                                continue;
                            }

                            if (isRestrictedStoreScope &&
                                !currentStoreCustomerIds.Contains(existingId.Value) &&
                                otherStoreCustomerIds.Contains(existingId.Value))
                            {
                                result.ItemsSkipped++;
                                result.Issues.Add(issueFactory.Create(
                                    context.Run.Id,
                                    DataSyncIssueSeverity.Error,
                                    DataSyncStage.Validation,
                                    "cross_store_customer_denied",
                                    $"Row {row.RowNumber} skipped: customer belongs to another store and cannot be modified from this store scope.",
                                    row.RowNumber,
                                    externalId ?? $"Row {row.RowNumber}",
                                    field: "Email"));
                                continue;
                            }

                            if (!scopeCustomersById.TryGetValue(existingId.Value, out var existingCustomer))
                            {
                                existingCustomer = await db.Customers.FirstOrDefaultAsync(c => c.Id == existingId.Value && !c.IsAnonymized, ct);
                                if (existingCustomer == null)
                                {
                                    result.ItemsSkipped++;
                                    continue;
                                }

                                scopeCustomersById[existingCustomer.Id] = existingCustomer;
                            }

                            targetCustomer = existingCustomer;
                            if (!string.IsNullOrWhiteSpace(firstName)) targetCustomer.FirstName = firstName;
                            if (!string.IsNullOrWhiteSpace(lastName)) targetCustomer.LastName = lastName;
                            if (!string.IsNullOrWhiteSpace(phone)) targetCustomer.Phone = DataSyncHelpers.Truncate(phone, 50);
                            if (!string.IsNullOrWhiteSpace(notes)) targetCustomer.Notes = DataSyncHelpers.Truncate(notes, 2000);
                            if (taxExemptRaw.HasValue)
                            {
                                if (isRestrictedStoreScope &&
                                    taxExemptRaw.Value &&
                                    !targetCustomer.TaxExempt &&
                                    (otherStoreCustomerIds.Contains(targetCustomer.Id) || targetCustomer.MemberKey.HasValue))
                                {
                                    result.Issues.Add(issueFactory.Create(
                                        context.Run.Id,
                                        DataSyncIssueSeverity.Warning,
                                        DataSyncStage.Validation,
                                        "tax_exempt_escalation_blocked",
                                        $"Row {row.RowNumber}: TaxExempt elevation ignored in restricted store scope for a shared or member-linked customer.",
                                        row.RowNumber,
                                        externalId ?? $"Row {row.RowNumber}",
                                        field: "TaxExempt"));
                                }
                                else
                                {
                                    targetCustomer.TaxExempt = taxExemptRaw.Value;
                                }
                            }

                            if (!string.IsNullOrWhiteSpace(taxExemptionNumber)) targetCustomer.TaxExemptionNumber = taxExemptionNumber;
                            if (acceptsEmailRaw.HasValue && acceptsEmailRaw.Value != targetCustomer.AcceptsMarketing)
                            {
                                targetCustomer.AcceptsMarketing = acceptsEmailRaw.Value;
                                targetCustomer.AcceptsMarketingUpdatedAtUtc = DateTime.UtcNow;
                                targetCustomer.MarketingConsentSource = Constants.MarketingConsentSources.Import;
                                targetCustomer.MarketingOptInLevel = acceptsEmailRaw.Value
                                    ? Customers.Models.MarketingOptInLevel.SingleOptIn
                                    : Customers.Models.MarketingOptInLevel.Unknown;
                            }
                            if (tags.Count > 0)
                            {
                                var mergedTags = targetCustomer.Tags.Concat(tags).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                                targetCustomer.SetTags(mergedTags);
                            }

                            ApplyCustomerExtendedData(targetCustomer.ExtendedData, externalId, acceptsSms, acceptsWhatsApp, synthesizedEmail);
                            targetCustomer.DateUpdated = DateTime.UtcNow;
                            db.Entry(targetCustomer).Property(c => c.ExtendedData).IsModified = true;

                            result.ItemsUpdated++;
                            var updatedRecord = recordFactory.Create(context.Run.Id, "Customer", targetCustomer.Id, DataSyncRecordAction.Updated, normalizedEmail);
                            result.Records.Add(updatedRecord);
                            context.SharedRecords.Add(updatedRecord);
                        }
                        else
                        {
                            var extended = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                            ApplyCustomerExtendedData(extended, externalId, acceptsSms, acceptsWhatsApp, synthesizedEmail);

                            targetCustomer = customerFactory.CreateForImport(new ImportCustomerCreationParameters
                            {
                                Email = normalizedEmail,
                                FirstName = firstName,
                                LastName = lastName,
                                Phone = DataSyncHelpers.Truncate(phone, 50),
                                Notes = DataSyncHelpers.Truncate(notes, 2000),
                                TaxExempt = taxExempt,
                                TaxExemptionNumber = taxExemptionNumber,
                                AcceptsMarketing = acceptsEmail,
                                Tags = tags,
                                ExtendedData = extended
                            });

                            db.Customers.Add(targetCustomer);
                            scopeCustomersById[targetCustomer.Id] = targetCustomer;
                            emailToCustomerId[normalizedEmail] = targetCustomer.Id;
                            currentStoreCustomerIds.Add(targetCustomer.Id);
                            if (!string.IsNullOrWhiteSpace(externalId))
                            {
                                externalIdToCustomerId[externalId] = targetCustomer.Id;
                            }

                            result.ItemsCreated++;
                            var createdRecord = recordFactory.Create(context.Run.Id, "Customer", targetCustomer.Id, DataSyncRecordAction.Created, normalizedEmail);
                            result.Records.Add(createdRecord);
                            context.SharedRecords.Add(createdRecord);
                        }

                        // Persist default address + any API additional addresses cleanly with deduplication
                        var existingHashes = await GetOrLoadAddressHashesAsync(db, targetCustomer.Id, existingId.HasValue, scopeAddressHashes, ct);
                        localAddressesCreated += AddCustomerAddresses(db, targetCustomer, row, firstName, lastName, existingHashes);
                    }

                    await db.SaveChangesAsync(ct);
                    return localAddressesCreated;
                });
                scope.Complete();
            }

            addressesCreated += batchAddresses;
            result.ItemsProcessed = Math.Min(batchStart + batch.Count, mappedRows.Count);

            if (context.ReportProgressAsync != null)
            {
                await context.ReportProgressAsync(new DataSyncProgressUpdate
                {
                    RunId = context.Run.Id,
                    EntityType = DataSyncEntityType.Customers,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Running,
                    StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Running),
                    StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Running),
                    Stage = $"Importing customers {result.ItemsProcessed}/{mappedRows.Count}",
                    ProcessedItems = result.ItemsProcessed,
                    TotalItems = mappedRows.Count,
                    CreatedCount = result.ItemsCreated,
                    UpdatedCount = result.ItemsUpdated,
                    SkippedCount = result.ItemsSkipped,
                    WarningCount = result.WarningCount,
                    ErrorCount = result.ErrorCount
                }, ct);
            }
        }

        result.SummaryMetrics["AddressesCreated"] = addressesCreated;
        logger.LogInformation("Customer import run {RunId}: created {Created}, updated {Updated}, skipped {Skipped}, addresses {Addresses}",
            context.Run.Id, result.ItemsCreated, result.ItemsUpdated, result.ItemsSkipped, addressesCreated);

        return result;
    }

    internal int ExportBatchSize { get; set; } = 500;

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var rows = new List<Dictionary<string, string?>>();
        var itemCounter = new int[1];

        await foreach (var row in StreamExportRowsAsync(itemCounter, cancellationToken))
        {
            rows.Add((Dictionary<string, string?>)row);
        }

        return (itemCounter[0], headers, rows);
    }

    public async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var itemCounter = new int[1];

        var rowCount = await csvEngine.WriteCsvAsync(
            outputStream,
            headers,
            StreamExportRowsAsync(itemCounter, cancellationToken),
            sanitizeFormulas: true,
            cancellationToken);

        return (itemCounter[0], rowCount);
    }

    private static string[] BuildExportHeaders() =>
    [
        "Customer ID", "First Name", "Last Name", "Email", "Phone",
        "Accepts Email Marketing", "Tax Exempt", "Tags", "Note",
        "Default Address Company", "Default Address Address1", "Default Address Address2",
        "Default Address City", "Default Address Province Code", "Default Address Country Code",
        "Default Address Zip", "Default Address Phone"
    ];

    private async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> StreamExportRowsAsync(
        int[] itemCounter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, ExportBatchSize);
        Guid? lastId = null;
        var isRestrictedStoreScope = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, cancellationToken);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<Customer> customers;
            Dictionary<Guid, CustomerAddress> defaultAddresses;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (customers, defaultAddresses) = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = db.Customers.AsNoTracking().Where(c => !c.IsAnonymized);
                    if (isRestrictedStoreScope && storeContext != null)
                    {
                        var storeInvoiceCustomerIds = db.Invoices
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, i => i.StoreId)
                            .Select(i => i.CustomerId);
                        var storeRunIds = db.DataSyncRuns
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, r => r.StoreId)
                            .Select(r => r.Id);
                        var storeImportedCustomerIds = db.DataSyncRunRecords
                            .AsNoTracking()
                            .Where(r => r.EntityKind == "Customer" &&
                                        r.Action == DataSyncRecordAction.Created &&
                                        storeRunIds.Contains(r.RunId))
                            .Select(r => r.EntityId);
                        query = query.Where(c =>
                            storeInvoiceCustomerIds.Contains(c.Id) ||
                            storeImportedCustomerIds.Contains(c.Id));
                    }

                    if (lastId.HasValue)
                    {
                        var cursor = lastId.Value;
                        query = query.Where(c => c.Id.CompareTo(cursor) > 0);
                    }

                    var batch = await query
                        .OrderBy(c => c.Id)
                        .Take(batchSize)
                        .ToListAsync(cancellationToken);

                    if (batch.Count == 0)
                    {
                        return (batch, new Dictionary<Guid, CustomerAddress>());
                    }

                    var customerIds = batch.Select(c => c.Id).ToList();
                    var addrs = await db.CustomerAddresses.AsNoTracking()
                        .Where(a => customerIds.Contains(a.CustomerId))
                        .OrderByDescending(a => a.IsDefault)
                        .ThenByDescending(a => a.DateUpdated)
                        .ToListAsync(cancellationToken);

                    var addrMap = new Dictionary<Guid, CustomerAddress>();
                    foreach (var a in addrs)
                    {
                        addrMap.TryAdd(a.CustomerId, a);
                    }

                    return (batch, addrMap);
                });
                scope.Complete();
            }

            if (customers.Count == 0)
            {
                yield break;
            }

            foreach (var c in customers)
            {
                itemCounter[0]++;
                defaultAddresses.TryGetValue(c.Id, out var addr);
                var externalId = c.ExtendedData.TryGetValue(ShopifyCustomerIdKey, out var extObj)
                    ? extObj.UnwrapJsonElement()?.ToString()
                    : c.Id.ToString();

                yield return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Customer ID"] = externalId,
                    ["First Name"] = c.FirstName,
                    ["Last Name"] = c.LastName,
                    ["Email"] = c.Email,
                    ["Phone"] = c.Phone,
                    ["Accepts Email Marketing"] = c.AcceptsMarketing ? "yes" : "no",
                    ["Tax Exempt"] = c.TaxExempt ? "yes" : "no",
                    ["Tags"] = string.Join(", ", c.Tags),
                    ["Note"] = c.Notes,
                    ["Default Address Company"] = addr?.Company,
                    ["Default Address Address1"] = addr?.AddressOne,
                    ["Default Address Address2"] = addr?.AddressTwo,
                    ["Default Address City"] = addr?.TownCity,
                    ["Default Address Province Code"] = addr?.CountyStateCode ?? addr?.CountyState,
                    ["Default Address Country Code"] = addr?.CountryCode,
                    ["Default Address Zip"] = addr?.PostalCode,
                    ["Default Address Phone"] = addr?.Phone
                };
            }

            lastId = customers[^1].Id;
            if (customers.Count < batchSize)
            {
                yield break;
            }
        }
    }

    private int AddCustomerAddresses(
        MerchelloDbContext db,
        Customer customer,
        DataSyncMappedRow row,
        string? firstName,
        string? lastName,
        HashSet<string> existingHashes)
    {
        var created = 0;
        var addr1 = DataSyncHelpers.Truncate(row.Get("AddressOne"), 500);
        var addr2 = DataSyncHelpers.Truncate(row.Get("AddressTwo"), 500);
        var city = DataSyncHelpers.Truncate(row.Get("AddressCity"), 200);
        var provinceCode = DataSyncHelpers.Truncate(row.Get("AddressProvinceCode"), 20);
        var countryCode = DataSyncHelpers.Truncate(row.Get("AddressCountryCode"), 10);
        var zip = DataSyncHelpers.Truncate(CleanLeadingApostrophe(row.Get("AddressPostalCode")), 20);
        var company = DataSyncHelpers.Truncate(row.Get("AddressCompany"), 200);
        var addrPhone = DataSyncHelpers.Truncate(CleanLeadingApostrophe(row.Get("AddressPhone")), 50);
        var fullName = DataSyncHelpers.Truncate($"{firstName} {lastName}".Trim(), 200);

        if (!string.IsNullOrWhiteSpace(addr1) || !string.IsNullOrWhiteSpace(city) || !string.IsNullOrWhiteSpace(countryCode))
        {
            var hash = BuildAddressHash(addr1, city, zip, countryCode);
            if (existingHashes.Add(hash))
            {
                var entity = customerAddressFactory.Create(
                    customer.Id,
                    "Default",
                    AddressType.Both,
                    isDefault: existingHashes.Count == 1,
                    name: string.IsNullOrWhiteSpace(fullName) ? null : fullName,
                    company: company,
                    addressOne: addr1,
                    addressTwo: addr2,
                    townCity: city,
                    countyState: provinceCode,
                    countyStateCode: provinceCode,
                    postalCode: zip,
                    country: countryCode,
                    countryCode: countryCode,
                    phone: addrPhone);

                db.CustomerAddresses.Add(entity);
                created++;
            }
        }

        // Additional addresses from Shopify Admin GraphQL API pull (if present)
        var extraJson = row.GetRaw("AdditionalAddressesJson");
        if (!string.IsNullOrWhiteSpace(extraJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(extraJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var idx = 1;
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var a1 = DataSyncHelpers.Truncate(GetJsonStr(el, "address1"), 500);
                        var cty = DataSyncHelpers.Truncate(GetJsonStr(el, "city"), 200);
                        var zp = DataSyncHelpers.Truncate(CleanLeadingApostrophe(GetJsonStr(el, "zip")), 20);
                        var cc = DataSyncHelpers.Truncate(GetJsonStr(el, "countryCodeV2") ?? GetJsonStr(el, "countryCode"), 10);

                        if (string.IsNullOrWhiteSpace(a1) && string.IsNullOrWhiteSpace(cty))
                        {
                            continue;
                        }

                        var hash = BuildAddressHash(a1, cty, zp, cc);
                        if (!existingHashes.Add(hash))
                        {
                            continue;
                        }

                        var pc = DataSyncHelpers.Truncate(GetJsonStr(el, "provinceCode"), 20);
                        var extraEntity = customerAddressFactory.Create(
                            customer.Id,
                            $"Address {++idx}",
                            AddressType.Both,
                            isDefault: false,
                            name: DataSyncHelpers.Truncate(GetJsonStr(el, "name"), 200),
                            company: DataSyncHelpers.Truncate(GetJsonStr(el, "company"), 200),
                            addressOne: a1,
                            addressTwo: DataSyncHelpers.Truncate(GetJsonStr(el, "address2"), 500),
                            townCity: cty,
                            countyState: pc,
                            countyStateCode: pc,
                            postalCode: zp,
                            country: cc,
                            countryCode: cc,
                            phone: DataSyncHelpers.Truncate(CleanLeadingApostrophe(GetJsonStr(el, "phone")), 50));

                        db.CustomerAddresses.Add(extraEntity);
                        created++;
                    }
                }
            }
            catch
            {
                // Ignore malformed optional additional addresses JSON
            }
        }

        return created;
    }

    private static async Task<HashSet<string>> GetOrLoadAddressHashesAsync(
        MerchelloDbContext db,
        Guid customerId,
        bool isExistingCustomer,
        Dictionary<Guid, HashSet<string>> cache,
        CancellationToken ct)
    {
        if (cache.TryGetValue(customerId, out var existing))
        {
            return existing;
        }

        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (isExistingCustomer)
        {
            var addrs = await db.CustomerAddresses.AsNoTracking()
                .Where(a => a.CustomerId == customerId)
                .Select(a => new { a.AddressOne, a.TownCity, a.PostalCode, a.CountryCode })
                .ToListAsync(ct);

            foreach (var a in addrs)
            {
                hashes.Add(BuildAddressHash(a.AddressOne, a.TownCity, a.PostalCode, a.CountryCode));
            }
        }

        cache[customerId] = hashes;
        return hashes;
    }

    private static string BuildAddressHash(string? addr1, string? city, string? zip, string? countryCode) =>
        $"{addr1?.Trim().ToLowerInvariant()}|{city?.Trim().ToLowerInvariant()}|{zip?.Trim().ToLowerInvariant()}|{countryCode?.Trim().ToUpperInvariant()}";

    private static void ApplyCustomerExtendedData(
        Dictionary<string, object> extendedData,
        string? externalId,
        bool? acceptsSms,
        bool? acceptsWhatsApp,
        bool synthesizedEmail)
    {
        if (!string.IsNullOrWhiteSpace(externalId))
        {
            extendedData[ShopifyCustomerIdKey] = externalId;
        }

        if (acceptsSms.HasValue)
        {
            extendedData[AcceptsSmsKey] = acceptsSms.Value;
        }

        if (acceptsWhatsApp.HasValue)
        {
            extendedData[AcceptsWhatsAppKey] = acceptsWhatsApp.Value;
        }

        if (synthesizedEmail)
        {
            extendedData[SynthesizedEmailKey] = true;
        }
    }

    private static List<string> ParseTags(string? rawTags) =>
        string.IsNullOrWhiteSpace(rawTags)
            ? []
            : rawTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    private static string? CleanLeadingApostrophe(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length >= 2 && value[0] == '\''
            ? value[1..].Trim()
            : value;

    private static string? GetJsonStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;
}
