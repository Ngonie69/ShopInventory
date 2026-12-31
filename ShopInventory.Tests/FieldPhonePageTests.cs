using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor.Services;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// The crate pages and the merchandisers' timesheets, which are used at a shop's back door: what a tap on a phone's
/// row opens, and what each page says when something was saved, deleted or could not be read.
/// </summary>
public sealed class FieldPhonePageTests
{
    // ── Crates: the form is a screen over the list ──────────────────────────

    [Fact]
    public async Task Editing_an_opening_balance_opens_the_form_and_going_back_drops_the_edit()
    {
        var balance = Balance();
        await using var page = await OpenBalancesAsync([balance]);
        Assert.Equal(false, page.Get("entryOpen"));

        await page.PressAsync("BeginOpeningBalanceEdit", balance);

        Assert.Equal(true, page.Get("entryOpen"));
        Assert.Equal(33m, page.Get("openingBalanceQuantity"));

        await page.PressAsync("CloseEntry");

        Assert.Equal(false, page.Get("entryOpen"));
        Assert.Null(page.Get("editingOpeningBalanceId"));
        Assert.Equal(0m, page.Get("openingBalanceQuantity"));
    }

    [Fact]
    public async Task Going_back_from_a_new_opening_balance_keeps_what_was_typed()
    {
        await using var page = await OpenBalancesAsync([Balance()]);
        page.Set("entryOpen", true);
        page.Set("openingBalanceQuantity", 18m);

        await page.PressAsync("CloseEntry");

        Assert.Equal(false, page.Get("entryOpen"));
        Assert.Equal(18m, page.Get("openingBalanceQuantity"));
    }

    /// <summary>The list is read again after a save, which clears the message, so the message has to come last.</summary>
    [Fact]
    public async Task A_saved_opening_balance_goes_back_to_the_list_and_says_it_was_saved()
    {
        var balance = Balance();
        await using var page = await OpenBalancesAsync([balance]);
        await page.PressAsync("BeginOpeningBalanceEdit", balance);

        var html = await page.PressAsync("SubmitOpeningBalanceAsync");

        Assert.Contains("Opening balance #103 was changed.", html);
        Assert.Equal(false, page.Get("entryOpen"));
    }

    [Fact]
    public async Task A_variance_opens_the_grv_form_with_itself_chosen_and_the_raised_grv_is_named()
    {
        await using var page = await Host<CrateGrvs>.OpenAsync("Admin", services => AddCrates(services, [Delivery(1), Delivery(2)], []));

        await page.PressAsync("OpenGrvFor", Delivery(2));

        Assert.Equal(true, page.Get("entryOpen"));
        Assert.Equal(2, page.Get("selectedGrvTransactionId"));

        page.Set("grvReason", "Counted three short.");
        page.Set("grvFile", StubProxy.Unused<IBrowserFile>());

        Assert.Contains("GRV-2210 was raised.", await page.PressAsync("SubmitGrvAsync"));
    }

    // ── Crate PODs ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_tap_on_a_delivery_opens_the_upload_for_it_and_the_outcome_is_said()
    {
        await using var page = await Host<CratePods>.OpenAsync("Driver", services => AddCrates(services, [Delivery(1), Delivery(2)], []));

        await page.PressAsync("OpenUploadFor", 2);

        Assert.Equal(true, page.Get("uploadOpen"));
        Assert.Equal(2, page.Get("selectedPodTransactionId"));

        page.Set("podFile", StubProxy.Unused<IBrowserFile>());

        Assert.Contains("The crate POD was uploaded.", await page.PressAsync("SubmitPodAsync"));
    }

    /// <summary>The page's own code used to stand in this sentence, because Razor read "record@if" as an address.</summary>
    [Theory]
    [InlineData(true, "record and delete signed.jpg?")]
    [InlineData(false, "record?")]
    public async Task The_delete_box_asks_in_a_sentence(bool hasDocument, string ends)
    {
        await using var page = await OpenHistoryAsync("Admin", Pod(hasDocument));

        await page.PressAsync("OpenPodRowAsync", Row(page));
        var pod = (CratePodSubmissionDto)page.Get("attachmentViewerPod")!;
        var html = await page.PressAsync("BeginDeleteAttachment", pod, pod.Attachments.FirstOrDefault()!);

        var words = Regex.Replace(Regex.Replace(html, "<[^>]+>", ""), @"\s+", " ");
        Assert.Matches("Remove the [^@{}?]*" + Regex.Escape(ends), words);
        Assert.DoesNotContain("@if", html);
    }

    /// <summary>A phone's row has no buttons, so what it opens is the only way to delete a record with no document.</summary>
    [Theory]
    [InlineData("Admin", true)]
    [InlineData("Manager", false)]
    public async Task A_submission_without_a_document_opens_too(string role, bool offersDelete)
    {
        await using var page = await OpenHistoryAsync(role, Pod(hasDocument: false));

        var html = await page.PressAsync("OpenPodRowAsync", Row(page));

        var viewer = html[html.IndexOf("podx-viewer", StringComparison.Ordinal)..];
        Assert.Contains("No document", viewer);
        Assert.Equal(offersDelete, viewer.Contains("Delete"));
    }

    /// <summary>Half past ten at night UTC is half past midnight in Harare, on the next day.</summary>
    [Fact]
    public async Task Crate_pods_are_shown_and_filtered_by_harares_day()
    {
        await using var page = await OpenHistoryAsync("Admin", Pod(hasDocument: true));

        Assert.Contains("00:30", page.Html);
        Assert.DoesNotContain("22:30", page.Html);

        page.Set("PodHistoryFromDate", new DateTime(2026, 3, 11));
        Assert.Single(Rows(page));

        page.Set("PodHistoryFromDate", null);
        page.Set("PodHistoryToDate", new DateTime(2026, 3, 10));
        Assert.Empty(Rows(page));
    }

    /// <summary>
    /// The browser holds no token, so the API's own address, which the attachment carries, answers it 401.
    /// </summary>
    [Fact]
    public async Task A_crate_file_is_asked_of_the_portal_and_not_the_api()
    {
        var browser = new FileBrowser(refusal: null);
        await using var page = await OpenHistoryAsync("Admin", PodWithPhoto(), browser);

        await page.PressAsync("OpenPodRowAsync", Row(page));
        await page.PressAsync("DownloadAttachmentAsync", PodWithPhoto().Attachments[0]);

        Assert.Equal(
            ["createAuthenticatedObjectUrl /download/crate-attachment/5", "downloadAuthenticatedFile /download/crate-attachment/5"],
            browser.Asked);
        Assert.Equal("blob:photo", page.Get("attachmentViewerUrl"));
    }

    [Theory]
    [InlineData("OpenPodRowAsync")]
    [InlineData("DownloadAttachmentAsync")]
    public async Task A_crate_file_that_is_refused_says_why(string press)
    {
        const string refusal = "You can only view your own crate POD attachments.";
        await using var page = await OpenHistoryAsync("Driver", PodWithPhoto(), new FileBrowser(refusal));

        var html = await page.PressAsync(press, press == "OpenPodRowAsync" ? Row(page) : PodWithPhoto().Attachments[0]);

        Assert.Contains(refusal, html);
        Assert.DoesNotContain("app.js", html);
        Assert.Equal(false, page.Get("showAttachmentViewer"));
    }

    /// <summary>A role let onto a crate page but not into its files would find every one of them broken.</summary>
    [Theory]
    [InlineData(typeof(CrateTracking))]
    [InlineData(typeof(CratePods))]
    [InlineData(typeof(CratePodHistory))]
    [InlineData(typeof(CrateGrvs))]
    public void Whoever_opens_a_crate_page_may_ask_for_its_files(Type page)
    {
        var onThePage = page.GetCustomAttribute<AuthorizeAttribute>()!.Roles!.Split(',');

        Assert.Empty(onThePage.Except(UserRoles.CrateAttachmentRoles.Split(',')));
    }

    [Theory]
    [InlineData(1, "1 crate")]
    [InlineData(0, "0 crates")]
    [InlineData(1204.5, "1,204.5 crates")]
    public void Crates_are_counted_in_words(decimal quantity, string says) => Assert.Equal(says, PodRowText.Crates(quantity));

    // ── Timesheets ──────────────────────────────────────────────────────────

    /// <summary>A search made from page three used to ask for page three of the new results, which may have only one.</summary>
    [Fact]
    public async Task A_timesheet_search_starts_at_its_first_page()
    {
        var asked = new List<(int Page, string? Customer)>();
        await using var page = await OpenTimesheetsAsync(args =>
        {
            asked.Add(((int)args[0]!, (string?)args[4]));
            return new TimesheetListResponse { TotalCount = 47, Entries = [Visit()] };
        });
        await page.PressAsync("GoToPage", 3);
        page.Set("filterCustomerCode", "HIL001");

        await page.PressAsync("SearchAsync");

        Assert.Equal([(1, null), (3, null), (1, "HIL001")], asked);
    }

    [Fact]
    public async Task Timesheets_that_could_not_be_read_say_so()
    {
        await using var page = await OpenTimesheetsAsync(_ => null);

        Assert.Contains("The timesheets could not be read.", page.Html);
    }

    /// <summary>Three of the four used to be counted from the visits on the page, beside a total for all of them.</summary>
    [Fact]
    public async Task The_timesheet_figures_are_the_whole_results_and_stay_put_as_the_pages_turn()
    {
        var finished = Visit();
        finished.CheckOutTime = finished.CheckInTime.AddMinutes(30);
        finished.DurationMinutes = 30;
        await using var page = await OpenTimesheetsAsync(args => new TimesheetListResponse
        {
            TotalCount = 47, CompletedCount = 42, ActiveCount = 5, TotalMinutes = 1265,
            Entries = (int)args[0]! == 1 ? [Visit(), Visit()] : [finished]
        });

        Assert.Equal(["47", "42", "5", "21h 5m"], TimesheetFigures(page.Html));
        Assert.Equal(["47", "42", "5", "21h 5m"], TimesheetFigures(await page.PressAsync("GoToPage", 2)));
    }

    /// <summary>The API is deployed separately. Until it sends the figures, neither a zero nor the page's own count is the answer.</summary>
    [Fact]
    public async Task Timesheet_figures_the_api_does_not_send_are_not_shown_as_zeros()
    {
        await using var page = await OpenTimesheetsAsync(_ => new TimesheetListResponse { TotalCount = 47, Entries = [Visit()] });

        Assert.Equal(["47", "—", "—", "—"], TimesheetFigures(page.Html));
    }

    [Fact]
    public async Task Timesheet_figures_that_are_zero_are_shown_as_zeros()
    {
        await using var page = await OpenTimesheetsAsync(_ =>
            new TimesheetListResponse { TotalCount = 0, CompletedCount = 0, ActiveCount = 0, TotalMinutes = 0 });

        Assert.Equal(["0", "0", "0", "0h 0m"], TimesheetFigures(page.Html));
    }

    [Theory]
    [InlineData(null, "10 Mar 2026, 08:12, not out yet")]
    [InlineData("2026-03-10T07:05:00", "10 Mar 2026, 08:12 to 09:05")]
    [InlineData("2026-03-10T22:30:00", "10 Mar 2026, 08:12 to 11 Mar, 00:30")]
    public async Task A_visits_times_stand_on_one_line(string? checkedOutUtc, string says)
    {
        var visit = Visit();
        visit.CheckOutTime = checkedOutUtc is null ? null : DateTime.Parse(checkedOutUtc, System.Globalization.CultureInfo.InvariantCulture);
        await using var page = await OpenTimesheetsAsync(_ => new TimesheetListResponse { TotalCount = 1, Entries = [visit] });

        Assert.Contains($">{says}<", page.Html);
    }

    /// <summary>The desktop says this with an icon and a tip, and a phone cannot hover.</summary>
    [Fact]
    public async Task A_visit_without_a_position_says_why_in_words()
    {
        var visit = Visit();
        visit.LocationUnavailableReason = "Location permission was refused";
        await using var page = await OpenTimesheetsAsync(_ => new TimesheetListResponse { TotalCount = 1, Entries = [visit] });

        Assert.Contains("<div class=\"ts-place-note\">Location permission was refused.</div>", page.Html);
        Assert.DoesNotContain(">Check-in map<", page.Html);
    }

    // ── What the pages are given ────────────────────────────────────────────

    private static CrateTransactionDto Balance() => new()
    {
        Id = 103, TransactionType = "OpeningBalance", ShopCardCode = "LAK001", ShopName = "Lakeview Lodge",
        ExpectedQuantity = 33, EffectiveDate = new DateTime(2026, 3, 10), Status = "Matched"
    };

    private static CrateTransactionDto Delivery(int id) => new()
    {
        Id = id, TransactionType = "Invoice", InvoiceDocEntry = 100 + id, InvoiceDocNum = 661200 + id, ShopCardCode = "HIL001",
        ShopName = "Hillside Superette", ExpectedQuantity = 26, DriverQuantity = 26, MerchandiserQuantity = 23, VarianceQuantity = -3,
        HasDriverPod = true, HasMerchandiserPod = true, EffectiveDate = new DateTime(2026, 3, 10), Status = "VariancePendingGrv"
    };

    private static readonly DateTime LateOnTheTenthUtc = new(2026, 3, 10, 22, 30, 0, DateTimeKind.Utc);

    private static CratePodSubmissionDto Pod(bool hasDocument) => new()
    {
        Id = 7, CrateTransactionId = 1, InvoiceDocNum = 661201, ShopCardCode = "HIL001", ShopName = "Hillside Superette",
        ExpectedQuantity = 26, Quantity = 26, SubmissionRole = "Driver", SubmittedByUserName = "t.moyo",
        SubmittedAt = LateOnTheTenthUtc,
        // Not a kind the page can show, so opening it reads no file.
        Attachments = hasDocument
            ? [new DocumentAttachmentDto { Id = 5, FileName = "signed.jpg", MimeType = "application/octet-stream", UploadedAt = LateOnTheTenthUtc }]
            : []
    };

    private static CratePodSubmissionDto PodWithPhoto()
    {
        var pod = Pod(hasDocument: true);
        pod.Attachments[0].MimeType = "image/jpeg";
        pod.Attachments[0].DownloadUrl = "/api/document/attachments/5/download";
        return pod;
    }

    private static TimesheetEntryDto Visit() => new()
    {
        Id = 1, Username = "r.ncube", FullName = "Rudo Ncube", CustomerCode = "HIL001", CustomerName = "Hillside Superette",
        CheckInTime = new DateTime(2026, 3, 10, 6, 12, 0, DateTimeKind.Utc)
    };

    private static void AddCrates(IServiceCollection services, List<CrateTransactionDto> transactions, List<CratePodSubmissionDto> pods)
    {
        services.AddSingleton<BrowserUploads>();
        services.AddSingleton(Nothing<IBusinessPartnerService>());
        services.AddSingleton(StubProxy.For<ICrateTrackingService>((method, _) => method.Name switch
        {
            nameof(ICrateTrackingService.GetTransactionsAsync) => Task.FromResult<List<CrateTransactionDto>?>([.. transactions]),
            nameof(ICrateTrackingService.GetPodsAsync) => Task.FromResult<List<CratePodSubmissionDto>?>([.. pods]),
            nameof(ICrateTrackingService.GetGrvsAsync) => Task.FromResult<List<CrateGrvDto>?>([]),
            nameof(ICrateTrackingService.UpdateOpeningBalanceAsync) =>
                Task.FromResult((true, "Opening balance #103 was changed.", (CrateTransactionDto?)null)),
            nameof(ICrateTrackingService.CreateCrateGrvAsync) => Task.FromResult((true, "GRV-2210 was raised.", (CrateGrvDto?)null)),
            nameof(ICrateTrackingService.UploadCratePodAsync) =>
                Task.FromResult((true, "The crate POD was uploaded.", (CratePodSubmissionDto?)null)),
            _ => null
        }));
    }

    private static Task<Host<CrateTracking>> OpenBalancesAsync(List<CrateTransactionDto> transactions) =>
        Host<CrateTracking>.OpenAsync("Admin", services => AddCrates(services, transactions, []));

    private static Task<Host<CratePodHistory>> OpenHistoryAsync(string role, CratePodSubmissionDto pod) =>
        Host<CratePodHistory>.OpenAsync(role, services => AddCrates(services, [Delivery(1)], [pod]));

    private static Task<Host<CratePodHistory>> OpenHistoryAsync(string role, CratePodSubmissionDto pod, IJSRuntime browser) =>
        Host<CratePodHistory>.OpenAsync(role, services =>
        {
            AddCrates(services, [Delivery(1)], [pod]);
            services.AddSingleton(browser);
        });

    private static List<object> Rows(Host<CratePodHistory> page) =>
        ((IEnumerable)page.Get("FilteredPodAttachmentRows")!).Cast<object>().ToList();

    private static object Row(Host<CratePodHistory> page) => Assert.Single(Rows(page));

    /// <summary>Total Visits, Completed, Active and Total Time, as they stand on the page.</summary>
    private static List<string> TimesheetFigures(string html) =>
        Regex.Matches(html, "<div class=\"ts-summary-value\">(.*?)</div>").Select(figure => figure.Groups[1].Value).ToList();

    private static Task<Host<Timesheets>> OpenTimesheetsAsync(Func<object?[], TimesheetListResponse?> answer) =>
        Host<Timesheets>.OpenAsync("Admin", services =>
        {
            services.AddMudServices();
            services.AddSingleton<IJSRuntime>(new NoBrowser());
            services.AddSingleton(StubProxy.For<ITimesheetService>((method, args) =>
                method.Name == nameof(ITimesheetService.GetTimesheetsAsync) ? Task.FromResult(answer(args!)) : null));
        });

    /// <summary>Notes each file the page asks for, and answers with a picture or as app.js throws a refusal.</summary>
    private sealed class FileBrowser(string? refusal) : IJSRuntime
    {
        public List<string> Asked { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (!identifier.Contains("Authenticated", StringComparison.Ordinal)) return ValueTask.FromResult<TValue>(default!);

            Asked.Add($"{identifier} {args![0]}");
            if (refusal is not null) throw new JSException($"{refusal}\nError: {refusal}\n    at fetchAuthenticatedBlob (app.js:551:15)");
            return ValueTask.FromResult(typeof(TValue) == typeof(string) ? (TValue)(object)"blob:photo" : default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    /// <summary>MudBlazor's own parts talk to the browser as they are drawn. None of what they ask for is needed here.</summary>
    private sealed class NoBrowser : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult<TValue>(default!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult<TValue>(default!);
    }
}
