using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Wave 3 regression tests for MEM-10:
/// - CustomerService.GetAllUniqueTagsAsync deduplicates TagsJson rows in SQL before JSON deserialization.
/// - SegmentCriteriaEvaluator pre-filters tag criteria case-insensitively on SQLite/SQL Server
///   while preserving exact JSON array matching and preventing substring false positives.
/// </summary>
[Collection("Integration Tests")]
public class Wave3CustomerTagsAndSegmentsTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICustomerService _customerService;
    private readonly ISegmentCriteriaEvaluator _evaluator;

    public Wave3CustomerTagsAndSegmentsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _customerService = fixture.GetService<ICustomerService>();
        _evaluator = fixture.GetService<ISegmentCriteriaEvaluator>();
    }

    [Fact]
    public async Task GetAllUniqueTagsAsync_DeduplicatesIdenticalTagArraysAndSortsCaseInsensitively()
    {
        var builder = _fixture.CreateDataBuilder();

        // Repeated identical tag arrays to exercise SQL Distinct()
        for (var i = 0; i < 15; i++)
        {
            var c = builder.CreateCustomer(email: $"repeat-{i}@example.com");
            c.SetTags(["VIP", "Wholesale"]);
        }

        var mixedCase = builder.CreateCustomer(email: "mixed@example.com");
        mixedCase.SetTags(["vip", "Beta", "Alpha"]);

        var noTags = builder.CreateCustomer(email: "none@example.com");
        noTags.SetTags([]);

        var nullTags = builder.CreateCustomer(email: "null@example.com");
        nullTags.TagsJson = null;

        await builder.SaveChangesAsync();

        // Act
        var tags = await _customerService.GetAllUniqueTagsAsync();

        // Assert: unique case-insensitive tags sorted alphabetically
        tags.Count.ShouldBe(4);
        tags.Select(t => t.ToLowerInvariant()).ShouldBe(["alpha", "beta", "vip", "wholesale"]);
    }

    [Fact]
    public async Task SegmentCriteriaEvaluator_TagContains_MatchesCaseInsensitivelyOnSqliteWithoutSubstringFalsePositives()
    {
        var builder = _fixture.CreateDataBuilder();

        var upperVip = builder.CreateCustomer(email: "upper@corp.test");
        upperVip.SetTags(["VIP", "Wholesale"]);

        var mixedVip = builder.CreateCustomer(email: "mixed@other.test");
        mixedVip.SetTags(["Vip", "Retail"]);

        var substringOnly = builder.CreateCustomer(email: "vipers@corp.test");
        substringOnly.SetTags(["vipers", "not-vip-tag"]);

        var prefixOnly = builder.CreateCustomer(email: "vi@corp.test");
        prefixOnly.SetTags(["vi"]);

        var emptyTags = builder.CreateCustomer(email: "empty@corp.test");
        emptyTags.SetTags([]);

        var nullTags = builder.CreateCustomer(email: "null@corp.test");
        nullTags.TagsJson = null;

        await builder.SaveChangesAsync();

        var containsVip = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria
                {
                    Field = nameof(SegmentCriteriaField.Tag),
                    Operator = SegmentCriteriaOperator.Contains,
                    Value = "vip"
                }
            ]
        };

        // Act
        var matchedPage = await _evaluator.QueryMatchingCustomersAsync(containsVip, page: 1, pageSize: 50);
        var matchedCount = await _evaluator.CountMatchingCustomersAsync(containsVip);

        // Assert
        matchedPage.TotalItems.ShouldBe(2);
        matchedCount.ShouldBe(2);
        matchedPage.Items.ShouldBe([upperVip.Id, mixedVip.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task SegmentCriteriaEvaluator_TagOperatorsAndCombinations_ReturnExactMatchesForAllAndAnyModes()
    {
        var builder = _fixture.CreateDataBuilder();

        var cVipWholesaleCorp = builder.CreateCustomer(email: "vip-whole@corp.test");
        cVipWholesaleCorp.SetTags(["VIP", "Wholesale"]);

        var cBetaOther = builder.CreateCustomer(email: "beta@other.test");
        cBetaOther.SetTags(["Beta"]);

        var cQuotedAndUnicode = builder.CreateCustomer(email: "special@corp.test");
        cQuotedAndUnicode.SetTags(["tier \"A\"", "café"]);

        var cNoTags = builder.CreateCustomer(email: "notags@corp.test");
        cNoTags.TagsJson = null;

        await builder.SaveChangesAsync();

        // 1. MatchMode.All: two positive tag criteria
        var bothTags = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "vip" },
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "wholesale" }
            ]
        };
        var bothMatches = await _evaluator.QueryMatchingCustomersAsync(bothTags, 1, 50);
        bothMatches.Items.ShouldBe([cVipWholesaleCorp.Id]);
        (await _evaluator.CountMatchingCustomersAsync(bothTags)).ShouldBe(1);

        // 2. MatchMode.Any: positive tag OR positive tag
        var anyTag = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.Any,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "vip" },
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "beta" }
            ]
        };
        var anyTagMatches = await _evaluator.QueryMatchingCustomersAsync(anyTag, 1, 50);
        anyTagMatches.Items.ShouldBe([cVipWholesaleCorp.Id, cBetaOther.Id], ignoreOrder: true);
        (await _evaluator.CountMatchingCustomersAsync(anyTag)).ShouldBe(2);

        // 3. Tag NotContains (must include null/empty tags and exclude "VIP" case-insensitively)
        var notVip = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.NotContains, Value = "vip" }
            ]
        };
        var notVipMatches = await _evaluator.QueryMatchingCustomersAsync(notVip, 1, 50);
        notVipMatches.Items.ShouldBe([cBetaOther.Id, cQuotedAndUnicode.Id, cNoTags.Id], ignoreOrder: true);
        (await _evaluator.CountMatchingCustomersAsync(notVip)).ShouldBe(3);

        // 4. Tag IsEmpty / IsNotEmpty
        var isEmpty = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.IsEmpty }]
        };
        (await _evaluator.QueryMatchingCustomersAsync(isEmpty, 1, 50)).Items.ShouldBe([cNoTags.Id]);
        (await _evaluator.CountMatchingCustomersAsync(isEmpty)).ShouldBe(1);

        var isNotEmpty = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.IsNotEmpty }]
        };
        (await _evaluator.CountMatchingCustomersAsync(isNotEmpty)).ShouldBe(3);

        // 5. Combined Tag + Non-Tag in MatchMode.All and MatchMode.Any
        var combinedAll = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Email), Operator = SegmentCriteriaOperator.EndsWith, Value = "@corp.test" },
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "vip" }
            ]
        };
        (await _evaluator.QueryMatchingCustomersAsync(combinedAll, 1, 50)).Items.ShouldBe([cVipWholesaleCorp.Id]);
        (await _evaluator.CountMatchingCustomersAsync(combinedAll)).ShouldBe(1);

        var combinedAny = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.Any,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Email), Operator = SegmentCriteriaOperator.Equals, Value = "notags@corp.test" },
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "beta" }
            ]
        };
        var combinedAnyMatches = await _evaluator.QueryMatchingCustomersAsync(combinedAny, 1, 50);
        combinedAnyMatches.Items.ShouldBe([cNoTags.Id, cBetaOther.Id], ignoreOrder: true);
        (await _evaluator.CountMatchingCustomersAsync(combinedAny)).ShouldBe(2);

        // 6. Special JSON-escaped / non-ASCII tags (must bypass SQL pre-filter safely and match exact)
        var quotedCriteria = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "tier \"a\"" }
            ]
        };
        (await _evaluator.QueryMatchingCustomersAsync(quotedCriteria, 1, 50)).Items.ShouldBe([cQuotedAndUnicode.Id]);
        (await _evaluator.CountMatchingCustomersAsync(quotedCriteria)).ShouldBe(1);

        var unicodeCriteria = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.Tag), Operator = SegmentCriteriaOperator.Contains, Value = "CAFÉ" }
            ]
        };
        (await _evaluator.QueryMatchingCustomersAsync(unicodeCriteria, 1, 50)).Items.ShouldBe([cQuotedAndUnicode.Id]);
        (await _evaluator.CountMatchingCustomersAsync(unicodeCriteria)).ShouldBe(1);
    }
}
