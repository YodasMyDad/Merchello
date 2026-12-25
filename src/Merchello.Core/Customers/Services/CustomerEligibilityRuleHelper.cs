using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Upsells.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Shared helper for updating customer GUID references embedded in JSON
/// <c>SpecificCustomers</c> eligibility rules on discounts and upsell rules.
/// </summary>
internal static class CustomerEligibilityRuleHelper
{
    internal static async Task<int> RemoveCustomerFromEligibilityRulesAsync(
        MerchelloDbContext db,
        Guid customerId,
        CancellationToken ct)
    {
        var updatedCount = 0;
        var idLower = customerId.ToString("D");
        var idUpper = idLower.ToUpperInvariant();

        var discounts = await db.Discounts
            .Where(d => d.EligibilityRulesJson != null &&
                        (d.EligibilityRulesJson.Contains(idLower) || d.EligibilityRulesJson.Contains(idUpper)))
            .ToListAsync(ct);

        foreach (var discount in discounts)
        {
            var rules = discount.EligibilityRules;
            var modified = false;

            foreach (var rule in rules)
            {
                if (rule.EligibilityType != DiscountEligibilityType.SpecificCustomers)
                {
                    continue;
                }

                var ids = rule.GetEligibilityIdsList();
                if (ids.RemoveAll(id => id == customerId) > 0)
                {
                    rule.EligibilityIds = JsonSerializer.Serialize(ids);
                    modified = true;
                }
            }

            if (modified)
            {
                discount.SetEligibilityRules(rules);
                discount.DateUpdated = DateTime.UtcNow;
                updatedCount++;
            }
        }

        var upsellRules = await db.UpsellRules
            .Where(u => u.EligibilityRulesJson != null &&
                        (u.EligibilityRulesJson.Contains(idLower) || u.EligibilityRulesJson.Contains(idUpper)))
            .ToListAsync(ct);

        foreach (var upsell in upsellRules)
        {
            var rules = upsell.EligibilityRules;
            var modified = false;

            foreach (var rule in rules)
            {
                if (rule.EligibilityType != UpsellEligibilityType.SpecificCustomers)
                {
                    continue;
                }

                var ids = rule.GetEligibilityIdsList();
                if (ids.RemoveAll(id => id == customerId) > 0)
                {
                    rule.EligibilityIds = JsonSerializer.Serialize(ids);
                    modified = true;
                }
            }

            if (modified)
            {
                upsell.SetEligibilityRules(rules);
                upsell.DateUpdated = DateTime.UtcNow;
                updatedCount++;
            }
        }

        return updatedCount;
    }

    /// <summary>
    /// Takes the customer's addresses out of the names and descriptions staff gave discounts and offers, for example
    /// "10% off for jo@example.com". The caller saves.
    /// </summary>
    internal static async Task RedactEmailsFromOffersAsync(
        MerchelloDbContext db,
        Guid customerId,
        IReadOnlyCollection<string> normalizedEmails,
        CancellationToken ct)
    {
        foreach (var email in normalizedEmails)
        {
            var discounts = await db.Discounts
                .Where(d => d.Name.ToLower().Contains(email) ||
                            (d.Description != null && d.Description.ToLower().Contains(email)))
                .ToListAsync(ct);
            var offers = await db.UpsellRules
                .Where(u => u.Name.ToLower().Contains(email) ||
                            (u.Description != null && u.Description.ToLower().Contains(email)))
                .ToListAsync(ct);
            if ((discounts.Count == 0 && offers.Count == 0) ||
                await db.Customers.AnyAsync(c => c.Id != customerId && !c.IsAnonymized && c.Email.ToLower() == email, ct))
            {
                continue;
            }

            foreach (var discount in discounts)
            {
                discount.Name = CustomerPrivacyService.RedactCustomerTokens(discount.Name, [email], string.Empty) ?? string.Empty;
                discount.Description = CustomerPrivacyService.RedactCustomerTokens(discount.Description, [email], string.Empty);
                discount.DateUpdated = DateTime.UtcNow;
            }

            foreach (var offer in offers)
            {
                offer.Name = CustomerPrivacyService.RedactCustomerTokens(offer.Name, [email], string.Empty) ?? string.Empty;
                offer.Description = CustomerPrivacyService.RedactCustomerTokens(offer.Description, [email], string.Empty);
                offer.DateUpdated = DateTime.UtcNow;
            }
        }
    }

    internal static async Task<int> ReassignCustomerInEligibilityRulesAsync(
        MerchelloDbContext db,
        Guid sourceCustomerId,
        Guid targetCustomerId,
        CancellationToken ct)
    {
        var updatedCount = 0;
        var idLower = sourceCustomerId.ToString("D");
        var idUpper = idLower.ToUpperInvariant();

        var discounts = await db.Discounts
            .Where(d => d.EligibilityRulesJson != null &&
                        (d.EligibilityRulesJson.Contains(idLower) || d.EligibilityRulesJson.Contains(idUpper)))
            .ToListAsync(ct);

        foreach (var discount in discounts)
        {
            var rules = discount.EligibilityRules;
            var modified = false;

            foreach (var rule in rules)
            {
                if (rule.EligibilityType != DiscountEligibilityType.SpecificCustomers)
                {
                    continue;
                }

                var ids = rule.GetEligibilityIdsList();
                if (ids.RemoveAll(id => id == sourceCustomerId) > 0)
                {
                    if (!ids.Contains(targetCustomerId))
                    {
                        ids.Add(targetCustomerId);
                    }

                    rule.EligibilityIds = JsonSerializer.Serialize(ids);
                    modified = true;
                }
            }

            if (modified)
            {
                discount.SetEligibilityRules(rules);
                discount.DateUpdated = DateTime.UtcNow;
                updatedCount++;
            }
        }

        var upsellRules = await db.UpsellRules
            .Where(u => u.EligibilityRulesJson != null &&
                        (u.EligibilityRulesJson.Contains(idLower) || u.EligibilityRulesJson.Contains(idUpper)))
            .ToListAsync(ct);

        foreach (var upsell in upsellRules)
        {
            var rules = upsell.EligibilityRules;
            var modified = false;

            foreach (var rule in rules)
            {
                if (rule.EligibilityType != UpsellEligibilityType.SpecificCustomers)
                {
                    continue;
                }

                var ids = rule.GetEligibilityIdsList();
                if (ids.RemoveAll(id => id == sourceCustomerId) > 0)
                {
                    if (!ids.Contains(targetCustomerId))
                    {
                        ids.Add(targetCustomerId);
                    }

                    rule.EligibilityIds = JsonSerializer.Serialize(ids);
                    modified = true;
                }
            }

            if (modified)
            {
                upsell.SetEligibilityRules(rules);
                upsell.DateUpdated = DateTime.UtcNow;
                updatedCount++;
            }
        }

        return updatedCount;
    }
}
