using System.Text.Json;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Removes an erased customer's email address from customer segments, without changing who else is in them.
/// </summary>
/// <remarks>
/// The rule stays, because a segment without rules can mean everyone. Its value becomes an address that nobody has.
/// "Equals" then still finds nobody else, and "does not equal" still finds everybody else.
/// </remarks>
internal static class CustomerSegmentEmailEraser
{
    /// <summary>
    /// Changes the segments, for the caller to save. Returns what staff should check.
    /// </summary>
    public static async Task<List<string>> EraseAsync(
        MerchelloDbContext db,
        Guid customerId,
        IReadOnlyCollection<string> normalizedEmails,
        DateTime nowUtc,
        CancellationToken ct)
    {
        List<string> warnings = [];
        foreach (var email in normalizedEmails)
        {
            var jsonEmail = CustomerPrivacyService.GetJsonEncodedLowerToken(email);
            var segments = await db.CustomerSegments
                .Where(s => (s.CriteriaJson != null &&
                             (s.CriteriaJson.ToLower().Contains(email) || s.CriteriaJson.ToLower().Contains(jsonEmail))) ||
                            s.Name.ToLower().Contains(email) ||
                            (s.Description != null && s.Description.ToLower().Contains(email)))
                .ToListAsync(ct);
            if (segments.Count == 0)
            {
                continue;
            }

            // An address on the customer's orders can be the address of another customer, such as a shared accounts mailbox.
            var otherEmails = (await db.Customers
                    .Where(c => c.Id != customerId && !c.IsAnonymized && c.Email.ToLower().Contains(email))
                    .Select(c => c.Email)
                    .Take(100)
                    .ToListAsync(ct))
                .Select(e => e.Trim().ToLowerInvariant())
                .ToList();
            if (await db.Customers.AnyAsync(
                    c => c.Id != customerId && !c.IsAnonymized && c.Email.ToLower() == email, ct))
            {
                continue;
            }

            foreach (var segment in segments)
            {
                segment.Name = CustomerPrivacyService.RedactCustomerTokens(segment.Name, [email], string.Empty) ?? string.Empty;
                segment.Description = CustomerPrivacyService.RedactCustomerTokens(segment.Description, [email], string.Empty);
                warnings.AddRange(EraseFromRules(segment, email, otherEmails).Select(field =>
                    $"The {field} rule of customer segment '{segment.Name}' held the customer's address and could not be replaced exactly. Check who is in the segment."));

                segment.DateUpdated = nowUtc;
            }
        }

        return warnings;
    }

    /// <returns>The fields of the rules that may now find other people than before.</returns>
    private static HashSet<string> EraseFromRules(CustomerSegment segment, string email, List<string> otherEmails)
    {
        List<SegmentCriteria>? rules;
        try
        {
            rules = JsonSerializer.Deserialize<List<SegmentCriteria>>(segment.CriteriaJson ?? "[]");
        }
        catch (JsonException)
        {
            // Nothing can evaluate this text, so only the address matters.
            segment.CriteriaJson = CustomerPrivacyService.RedactCustomerTokens(segment.CriteriaJson, [email], string.Empty);
            return [];
        }

        var isChanged = false;
        HashSet<string> inexactFields = [];
        foreach (var rule in rules ?? [])
        {
            if (!HoldsAddress(rule.Value, email) && !HoldsAddress(rule.Value2, email))
            {
                continue;
            }

            isChanged = true;
            var isEmailRule = string.Equals(rule.Field, nameof(SegmentCriteriaField.Email), StringComparison.OrdinalIgnoreCase);
            var finds = isEmailRule ? otherEmails.Where(other => Finds(rule.Operator, other, email)).ToList() : [];
            rule.Value2 = null;
            if (!isEmailRule)
            {
                // Other customers can have the address in this field, for example as a tag "referred by jo@example.com".
                inexactFields.Add(rule.Field);
            }

            if (finds.Count == 0)
            {
                rule.Value = $"erased-{Guid.NewGuid():N}@deleted.invalid";
            }
            else
            {
                // "Contains jo@example.com" also finds maryjo@example.com. Name that customer instead.
                rule.Value = finds[0];
                rule.Operator = rule.Operator == SegmentCriteriaOperator.NotContains
                    ? SegmentCriteriaOperator.NotEquals
                    : SegmentCriteriaOperator.Equals;
                if (finds.Count > 1)
                {
                    inexactFields.Add(rule.Field);
                }
            }
        }

        if (isChanged)
        {
            segment.CriteriaJson = JsonSerializer.Serialize(rules);
        }

        return inexactFields;
    }

    // Not "contains": the rule may name maryjo@example.com, who is someone else. The caller tells staff about a value that
    // can be read both ways.
    private static bool HoldsAddress(object? value, string email) =>
        PersonalDataText.FindEmail(value.UnwrapJsonElement()?.ToString(), [email]) == PersonalDataMatch.Certain;

    private static bool Finds(SegmentCriteriaOperator op, string other, string email) => op switch
    {
        SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains => other.Contains(email, StringComparison.Ordinal),
        SegmentCriteriaOperator.StartsWith => other.StartsWith(email, StringComparison.Ordinal),
        SegmentCriteriaOperator.EndsWith => other.EndsWith(email, StringComparison.Ordinal),
        _ => false
    };
}
