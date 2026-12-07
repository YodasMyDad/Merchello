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
