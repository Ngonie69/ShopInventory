using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ShopInventory.Web.Data;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;
using ActivityPage = ShopInventory.Web.Components.Pages.UserActivity;
using AuditTrailPage = ShopInventory.Web.Components.Pages.AuditTrail;

namespace ShopInventory.Tests;

/// <summary>
/// The activity pages still have this website's own rows when the API's log cannot be read. Those look
/// like a quiet day, so the page has to say that the rest is missing.
/// </summary>
public sealed class AuditPagesSayWhatIsMissingTests
{
    // ── User activity ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, true, "so both are incomplete")]
    [InlineData(true, false, "for the figures")]
    [InlineData(false, true, "for the list")]
    public async Task User_activity_says_which_part_is_incomplete(bool figures, bool rows, string? says)
    {
        await using var page = await OpenActivityAsync(new Log { FiguresIncomplete = figures, RowsIncomplete = rows });

        Assert.Equal(says is not null, page.Html.Contains("uac-msg"));
        if (says is not null)
            Assert.Contains(says, page.Html);
    }

    [Fact]
    public async Task User_activity_says_when_nothing_could_be_loaded_and_drops_the_last_figures()
    {
        var log = new Log();
        await using var page = await OpenActivityAsync(log);
        Assert.Equal(120, page.Get("totalActionsCount"));

        log.Fails = true;
        var html = await page.PressAsync("SetTimeRange", "week");

        Assert.Contains("The activity could not be loaded", html);
        Assert.Equal(0, page.Get("totalActionsCount"));

        log.Fails = false;
        Assert.DoesNotContain("uac-msg", await page.PressAsync("LoadDashboardData"));
    }

    /// <summary>
    /// Counting reads the whole period, so turning a page must not repeat it. A filter that was picked
    /// but not searched for yet applies from the next page on, as it always did, and does need a count.
    /// </summary>
    [Fact]
    public async Task User_activity_counts_again_only_when_the_filters_changed_or_the_count_was_incomplete()
    {
        var log = new Log();
        await using var page = await OpenActivityAsync(log);

        await page.PressAsync("OnPageChanged", 2);
        page.Set("userFilter", "tmoyo");
        await page.PressAsync("OnPageChanged", 3);
        await page.PressAsync("OnPageChanged", 4);
        Assert.Equal([(2, 120), (3, null), (4, 120)], log.PagesRead);

        log.PagesRead.Clear();
        log.RowsIncomplete = true;
        await page.PressAsync("OnPageChanged", 3);
        await page.PressAsync("OnPageChanged", 2);
        Assert.Equal([(3, 120), (2, null)], log.PagesRead);
    }

    // ── Audit trail ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task The_audit_trail_says_what_is_incomplete(bool rows, bool total, bool filters)
    {
        await using var page = await OpenTrailAsync(new Log { RowsIncomplete = rows, TotalIncomplete = total, FiltersIncomplete = filters });

        Assert.Equal(rows || total || filters, page.Html.Contains("aud-msg"));
        Assert.Equal(rows, page.Html.Contains("so the list is incomplete."));
        Assert.Equal(total, page.Html.Contains("The total could not be counted."));
        Assert.Equal(filters, page.Html.Contains("Some users and action types may be missing from the figures and the filters."));
    }

    /// <summary>This website's rows alone are not the total. Shown as one, it also ended the paging early.</summary>
    [Fact]
    public async Task The_audit_trail_does_not_pass_a_partial_total_off_as_the_total()
    {
        await using var whole = await OpenTrailAsync(new Log());
        Assert.Contains("120 records", whole.Html);

        await using var partial = await OpenTrailAsync(new Log { TotalIncomplete = true });
        Assert.DoesNotContain("120", partial.Html);
        Assert.Contains("Total not known", partial.Html);
        Assert.Equal(2, partial.Get("totalPages"));
    }

    // ── The log ─────────────────────────────────────────────────────────────

    private static Task<Host<ActivityPage>> OpenActivityAsync(Log log) => Host<ActivityPage>.OpenAsync("Admin", log.AddTo);

    private static Task<Host<AuditTrailPage>> OpenTrailAsync(Log log) => Host<AuditTrailPage>.OpenAsync("Admin", log.AddTo);

    private sealed class Log
    {
        private static readonly DateTime Now = DateTime.UtcNow;

        public bool FiguresIncomplete { get; init; }
        public bool RowsIncomplete { get; set; }
        public bool TotalIncomplete { get; init; }
        public bool FiltersIncomplete { get; init; }
        public bool Fails { get; set; }

        /// <summary>The pages turned to, and the total the page said it knew.</summary>
        public List<(int Page, int? KnownTotal)> PagesRead { get; } = [];

        public void AddTo(IServiceCollection services)
        {
            services.AddSingleton(StubProxy.For<IAuditService>(Answer));
            services.AddSingleton(StubProxy.For<IAppSettingsProvider>((method, _) =>
                method.Name == "get_PageSize" ? 25 : throw new InvalidOperationException(method.Name)));
        }

        private object? Answer(MethodInfo method, object?[]? args)
        {
            if (Fails)
                throw new InvalidOperationException("The database is not there.");

            switch (method.Name)
            {
                case nameof(IAuditService.LogAsync):
                    return Task.CompletedTask;
                case nameof(IAuditService.GetActivityDashboardAsync):
                    return Task.FromResult(new ActivityDashboardResult
                    {
                        Stats = new ActivityStats { ActiveUsers = 1, TotalActions = 120, ApiUnavailable = FiguresIncomplete },
                        Activities = Activities()
                    });
                case nameof(IAuditService.GetActivityLogsAsync):
                    PagesRead.Add(((int)args![4]!, (int?)args[6]));
                    return Task.FromResult(Activities());
                case nameof(IAuditService.GetFilterOptionsAsync):
                    return Task.FromResult(new AuditFilterOptions(["tmoyo"], ["Login"], FiltersIncomplete));
                case nameof(IAuditService.GetLogCountAsync):
                    return Task.FromResult(new AuditLogCount(120, TotalIncomplete));
                case nameof(IAuditService.GetLogPageAsync):
                    return Task.FromResult(new AuditLogPageResult
                    {
                        Items = [new AuditLog { Id = 1, Username = "tmoyo", UserRole = "Cashier", Action = "Login", Timestamp = Now }],
                        HasMore = true,
                        ApiUnavailable = RowsIncomplete
                    });
                default:
                    return null;
            }
        }

        private ActivityLogResult Activities() => new()
        {
            Items = [new ActivityPage.ActivityLog { Username = "tmoyo", Action = "Login", IsSuccess = true, Timestamp = Now }],
            TotalCount = 120,
            TotalPages = 5,
            ApiUnavailable = RowsIncomplete
        };
    }
}
