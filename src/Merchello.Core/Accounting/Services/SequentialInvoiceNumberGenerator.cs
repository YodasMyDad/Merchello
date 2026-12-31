using System.Globalization;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Default sequential invoice number generator supporting customizable templates
/// ({Prefix}, {Seq}, {Seq:D6}, {Year}, {Month}, {Day}, {StoreKey}) while preserving
/// exact legacy "{Prefix}{Seq:D4}" output when no template is configured.
/// </summary>
public partial class SequentialInvoiceNumberGenerator : IInvoiceNumberGenerator
{
    private const int PageSize = 50;
    private const int MaxPages = 5;
    private const int MaxSteps = 100;

    [GeneratedRegex(@"\{Seq(?::(?<fmt>[A-Za-z0-9]+))?\}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SeqTokenRegex();

    /// <inheritdoc />
    public string FormatNumber(InvoiceNumberGenerationContext context)
    {
        var prefix = context.Prefix ?? string.Empty;
        if (string.IsNullOrWhiteSpace(context.Template))
        {
            return $"{prefix}{context.Sequence:D4}";
        }

        var rendered = ReplaceStaticTokens(context.Template.Trim(), context);
        if (SeqTokenRegex().IsMatch(rendered))
        {
            return SeqTokenRegex().Replace(rendered, match =>
            {
                var fmt = match.Groups["fmt"].Value;
                if (string.IsNullOrWhiteSpace(fmt))
                {
                    return context.Sequence.ToString(CultureInfo.InvariantCulture);
                }

                try
                {
                    return context.Sequence.ToString(fmt, CultureInfo.InvariantCulture);
                }
                catch (FormatException)
                {
                    return context.Sequence.ToString("D4", CultureInfo.InvariantCulture);
                }
            });
        }

        // If merchant omitted {Seq} from custom template, append sequence to guarantee uniqueness
        return $"{rendered}{context.Sequence:D4}";
    }

    /// <inheritdoc />
    public async Task<string> GenerateNextAsync(
        MerchelloDbContext db,
        InvoiceNumberGenerationContext context,
        CancellationToken cancellationToken = default)
    {
        var prefix = context.Prefix ?? string.Empty;
        var hasCustomTemplate = !string.IsNullOrWhiteSpace(context.Template);

        string lookupPrefix;
        string lookupSuffix = string.Empty;
        string? seqFormat = null;

        if (!hasCustomTemplate)
        {
            lookupPrefix = prefix;
        }
        else
        {
            var renderedStatic = ReplaceStaticTokens(context.Template!.Trim(), context);
            var seqMatch = SeqTokenRegex().Match(renderedStatic);
            if (seqMatch.Success)
            {
                lookupPrefix = renderedStatic[..seqMatch.Index];
                lookupSuffix = renderedStatic[(seqMatch.Index + seqMatch.Length)..];
                seqFormat = seqMatch.Groups["fmt"].Value;
            }
            else
            {
                lookupPrefix = renderedStatic;
            }
        }

        var scopeFilter = await ResolveStoreScopeFilterAsync(db, context, cancellationToken);
        var numbers = QueryNumbers(db, lookupPrefix, lookupSuffix, scopeFilter);
        var sequence = await FindMaxSequenceNumberAsync(numbers, ReadSequence, cancellationToken) + 1;

        // Numbers of another form can hide the newest ones of this form: imported orders, or orders from before the
        // template was changed, with more leading zeros. So go on after the highest number that looks like the new one.
        for (var step = 1; ; step++)
        {
            var number = FormatNumber(new InvoiceNumberGenerationContext
            {
                Prefix = prefix,
                Template = context.Template,
                StoreKey = context.StoreKey,
                StoreId = context.StoreId,
                Sequence = sequence,
                UtcNow = context.UtcNow
            });

            // The limit is for a template that gives the same text for every number. Saving the order then fails.
            var highest = await FindHighestLikeAsync(numbers, number, sequence, ReadSequence, cancellationToken);
            if (highest == null || step == MaxSteps)
            {
                return number;
            }

            sequence = Math.Max(sequence, highest.Value) + 1;
        }

        long? ReadSequence(string number)
        {
            var parseStyle = seqFormat switch
            {
                ['X' or 'x', ..] => NumberStyles.HexNumber,
                ['N' or 'n', ..] => NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint,
                _ => NumberStyles.None
            };

            return number.Length > lookupPrefix.Length + lookupSuffix.Length &&
                   long.TryParse(number.AsSpan(lookupPrefix.Length, number.Length - lookupPrefix.Length - lookupSuffix.Length), parseStyle, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
    }

    private static async Task<StoreScopeFilter?> ResolveStoreScopeFilterAsync(
        MerchelloDbContext db,
        InvoiceNumberGenerationContext context,
        CancellationToken cancellationToken)
    {
        if (context.StoreId.HasValue && context.StoreId.Value != Guid.Empty)
        {
            var isDefault = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => s.Id == context.StoreId.Value)
                .Select(s => (bool?)s.IsDefault)
                .FirstOrDefaultAsync(cancellationToken) ?? string.Equals(context.StoreKey, Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase);
            return new StoreScopeFilter(IsAllStores: false, IsDefaultStore: isDefault, StoreId: context.StoreId.Value);
        }

        if (StoreContext.TryGetAmbientScopeFilter() is { IsAllStores: false } ambient)
        {
            return ambient;
        }

        if (!string.IsNullOrWhiteSpace(context.StoreKey))
        {
            var normalizedKey = context.StoreKey.Trim().ToLowerInvariant();
            var matched = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => s.StoreKey == normalizedKey)
                .Select(s => new { s.Id, s.IsDefault })
                .FirstOrDefaultAsync(cancellationToken);
            if (matched != null)
            {
                return new StoreScopeFilter(IsAllStores: false, IsDefaultStore: matched.IsDefault, StoreId: matched.Id);
            }
        }

        return null;
    }

    private static string ReplaceStaticTokens(string template, InvoiceNumberGenerationContext context)
    {
        var utcNow = context.UtcNow == default ? DateTime.UtcNow : context.UtcNow;
        var storeKey = string.IsNullOrWhiteSpace(context.StoreKey)
            ? "DEFAULT"
            : context.StoreKey.Trim().ToUpperInvariant();

        return template
            .Replace("{Prefix}", context.Prefix ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{Year}", utcNow.Year.ToString("D4", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{Month}", utcNow.Month.ToString("D2", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{Day}", utcNow.Day.ToString("D2", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{StoreKey}", storeKey, StringComparison.OrdinalIgnoreCase);
    }

    private static IQueryable<string> QueryNumbers(
        MerchelloDbContext db,
        string lookupPrefix,
        string lookupSuffix,
        StoreScopeFilter? scopeFilter)
    {
        var query = db.Invoices
            .AsNoTracking()
            .Where(i => i.InvoiceNumber.StartsWith(lookupPrefix));

        if (scopeFilter != null)
        {
            query = query.ApplyStoreScope(scopeFilter, i => i.StoreId);
        }

        if (!string.IsNullOrEmpty(lookupSuffix))
        {
            query = query.Where(i => i.InvoiceNumber.EndsWith(lookupSuffix));
        }

        return query.Select(i => i.InvoiceNumber);
    }

    /// <summary>
    /// The highest sequence among the numbers with the length of the given one, from that number on. Null when there is
    /// none, so when the given number is free and the newest of its form.
    /// </summary>
    private static async Task<long?> FindHighestLikeAsync(
        IQueryable<string> numbers,
        string number,
        long sequence,
        Func<string, long?> readSequence,
        CancellationToken cancellationToken)
    {
        var length = number.Length;
        var sameForm = numbers.Where(n => n.Length == length && string.Compare(n, number) >= 0);
        var query = sameForm;

        while (true)
        {
            var batch = await query.OrderByDescending(n => n).Take(PageSize).ToListAsync(cancellationToken);
            foreach (var existing in batch)
            {
                // With the same length, the order of the text is the order of the numbers
                if (string.Equals(existing, number, StringComparison.OrdinalIgnoreCase))
                {
                    return sequence;
                }

                if (readSequence(existing) is { } found)
                {
                    return found;
                }
            }

            if (batch.Count < PageSize)
            {
                return null;
            }

            var last = batch[^1];
            query = sameForm.Where(n => string.Compare(n, last) < 0);
        }
    }

    private static async Task<long> FindMaxSequenceNumberAsync(
        IQueryable<string> numbers,
        Func<string, long?> readSequence,
        CancellationToken cancellationToken)
    {
        long maxNumber = 0;
        int? cursorLength = null;
        string? cursorInvoiceNumber = null;

        for (var page = 0; page < MaxPages; page++)
        {
            var query = numbers;
            if (cursorLength.HasValue && cursorInvoiceNumber != null)
            {
                var length = cursorLength.Value;
                var number = cursorInvoiceNumber;
                query = query.Where(n => n.Length < length || (n.Length == length && string.Compare(n, number) < 0));
            }

            var batch = await query
                .OrderByDescending(n => n.Length)
                .ThenByDescending(n => n)
                .Take(PageSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                break;
            }

            foreach (var existingNumber in batch)
            {
                maxNumber = Math.Max(maxNumber, readSequence(existingNumber) ?? 0);
            }

            if (maxNumber > 0 || batch.Count < PageSize)
            {
                break;
            }

            var last = batch[^1];
            cursorLength = last.Length;
            cursorInvoiceNumber = last;
        }

        return maxNumber;
    }
}
