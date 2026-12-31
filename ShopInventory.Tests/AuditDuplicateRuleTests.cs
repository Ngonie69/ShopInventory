using ApiRule = ShopInventory.Features.UserActivity.AuditDuplicateRule;
using ApiFilter = ShopInventory.Features.UserActivity.AuditDuplicateFilter;
using WebRule = ShopInventory.Web.Services.AuditDuplicateRule;
using WebFilter = ShopInventory.Web.Services.AuditDuplicateFilter;

namespace ShopInventory.Tests;

/// <summary>
/// When two audit rows are one action recorded twice. The Web and the API each carry the rule, and the
/// Web sends the API keys it worked out itself, so the two copies must not drift apart.
/// </summary>
public sealed class AuditDuplicateRuleTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);

    private sealed record Row(
        string? User = "tmoyo", string? Role = "Cashier", string? Action = "CreateInvoice", string? EntityType = "Invoice",
        string? EntityId = "42", string? Details = null, string? Error = null, bool IsSuccess = true)
    {
        public long ApiKey => ApiRule.KeyOf(User, Role, Action, EntityType, EntityId, Details, Error, IsSuccess);
        public long WebKey => WebRule.KeyOf(User, Role, Action, EntityType, EntityId, Details, Error, IsSuccess);
    }

    [Fact]
    public void The_web_and_the_api_give_a_row_the_same_key()
    {
        string?[] words = [null, "", "  ", "-", "tmoyo", "T.Moyo", "Sales Order", "INV-0042", "Chikwanha, Rumbi", "Ndébélé", "价格", "\U0001F512 7"];
        var random = new Random(20261231);
        string? Word() => words[random.Next(words.Length)];

        for (var i = 0; i < 2000; i++)
        {
            var row = new Row(Word(), Word(), Word(), Word(), Word(), Word(), Word(), random.Next(2) == 0);
            Assert.True(row.ApiKey == row.WebKey, $"The two copies of the rule disagree on {row}.");
        }

        Assert.Equal(ApiRule.Window, WebRule.Window);
    }

    /// <summary>The two apps do not spell everything alike, so only letters and digits count, whatever their case.</summary>
    [Fact]
    public void Spelling_that_differs_only_in_case_and_punctuation_is_the_same_row()
    {
        var row = new Row(User: "T.Moyo", EntityType: "Sales Order", EntityId: "SO-42");

        Assert.Equal(row.ApiKey, (row with { User = "tmoyo", EntityType = "SalesOrder", EntityId = "so42" }).ApiKey);
    }

    [Fact]
    public void A_row_that_differs_in_who_what_or_outcome_is_another_action()
    {
        var row = new Row();
        Row[] others =
        [
            row with { User = "rchikwanha" }, row with { Role = "Admin" }, row with { Action = "CancelInvoice" },
            row with { EntityType = "Payment" }, row with { EntityId = "43" }, row with { IsSuccess = false },
            // The same letters, divided differently between the parts.
            row with { EntityType = "Invoice4", EntityId = "2" }
        ];

        Assert.All(others, other => Assert.NotEqual(row.ApiKey, other.ApiKey));
    }

    [Fact]
    public void Details_count_only_without_an_entity_and_the_error_only_on_a_failure()
    {
        var named = new Row(Details: "one", Error: "one");
        Assert.Equal(named.ApiKey, (named with { Details = "two", Error = "two" }).ApiKey);

        var unnamed = new Row(EntityType: null, EntityId: "-", Details: "one");
        Assert.NotEqual(unnamed.ApiKey, (unnamed with { Details = "two" }).ApiKey);

        var failed = new Row(IsSuccess: false, Error: "one");
        Assert.NotEqual(failed.ApiKey, (failed with { Error = "two" }).ApiKey);
    }

    /// <summary>
    /// The five seconds run from the last row that was kept, not from the last one seen, so a steady
    /// stream of the same action is thinned rather than counted once.
    /// </summary>
    [Fact]
    public void The_window_is_measured_from_the_row_that_was_kept()
    {
        double[] secondsAgo = [0, 3, 5, 5.001, 8, 10.001, 10.002];
        bool[] expected = [true, false, false, true, false, false, true];

        var (api, web) = (new ApiFilter(), new WebFilter());
        Assert.Equal(expected, secondsAgo.Select(ago => api.Keep(1, Now.AddSeconds(-ago))));
        Assert.Equal(expected, secondsAgo.Select(ago => web.Keep(1, Now.AddSeconds(-ago))));
    }

    /// <summary>The filter forgets keys it can no longer match. Forgetting one too early would count a repeat.</summary>
    [Fact]
    public void Repeats_are_still_caught_after_many_other_rows()
    {
        var filter = new ApiFilter();
        var rows = Enumerable.Range(0, 50_000).Select(i => (Key: (long)i, At: Now.AddMilliseconds(-i))).ToList();

        // Each row comes back 4.9 seconds later in the reading, 4,900 other rows on.
        var kept = rows.Concat(rows.Select(row => (row.Key, At: row.At.AddSeconds(-4.9))))
            .OrderByDescending(row => row.At)
            .Count(row => filter.Keep(row.Key, row.At));

        Assert.Equal(rows.Count, kept);
    }
}
