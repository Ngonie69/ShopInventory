using System.Collections;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// The crate POD pages: which deliveries are still to do, one POD uploaded from the list, a batch matched by its files'
/// names, and an uploaded document opened beside the list.
/// </summary>
public sealed class CratePodPageTests
{
    // ── The list ────────────────────────────────────────────────────────────

    /// <summary>A driver has nothing more to do for a delivery that waits on the merchandiser.</summary>
    [Theory]
    [InlineData("Admin", new[] { 1, 2 })]
    [InlineData("Driver", new[] { 1 })]
    [InlineData("Merchandiser", new[] { 1, 2 })]
    [InlineData("Manager", new[] { 1, 2 })]
    public async Task The_list_opens_on_what_the_reader_still_has_to_do(string role, int[] ids)
    {
        await using var page = await OpenAsync(role, [Untouched(1), DriverIn(2), BothIn(3)]);

        Assert.Equal(ids, Listed(page).Order());
    }

    [Fact]
    public async Task A_search_says_when_the_delivery_is_one_that_is_done()
    {
        await using var page = await OpenAsync("Admin", [Untouched(1), BothIn(3)]);

        page.Set("TransactionFilterSearch", "15503");
        Assert.Empty(Listed(page));
        Assert.Contains("Show the one match in all deliveries", await page.DrawAsync());

        await page.PressAsync("SearchEverything");
        Assert.Equal([3], Listed(page));
    }

    [Theory]
    [InlineData("", -400, true)]
    [InlineData("1", 0, true)]
    [InlineData("1", -1, false)]
    [InlineData("7", -6, true)]
    [InlineData("7", -7, false)]
    [InlineData("7", 1, false)]
    public void Spans_count_back_from_harares_today(string span, int day, bool isIn) =>
        Assert.Equal(isIn, PodDateSpan.Includes(span, null, null, IAuditService.ToCAT(DateTime.UtcNow).AddDays(day)));

    // ── One invoice ─────────────────────────────────────────────────────────

    /// <summary>One shop's signed sheet must not go to the next shop.</summary>
    [Fact]
    public async Task Picking_another_delivery_starts_clean_and_going_back_to_one_does_not()
    {
        await using var page = await OpenAsync("Admin", [Untouched(1), Untouched(2)]);
        await page.PressAsync("OpenUploadFor", 1);
        page.Set("podFile", new ChosenFile("sheet.jpg"));
        page.Set("podQuantity", 7m);

        page.Set("uploadOpen", false);
        await page.PressAsync("OpenUploadFor", 1);
        Assert.NotNull(page.Get("podFile"));
        Assert.Equal(7m, page.Get("podQuantity"));

        await page.PressAsync("OpenUploadFor", 2);
        Assert.Null(page.Get("podFile"));
        Assert.Equal(24m, page.Get("podQuantity"));
    }

    [Fact]
    public async Task The_side_that_is_missing_is_the_one_offered()
    {
        await using var page = await OpenAsync("Admin", [Untouched(1), DriverIn(2)]);

        Assert.Contains("Upload driver POD", await page.PressAsync("OpenUploadFor", 1));
        Assert.Contains("Upload merchandiser POD", await page.PressAsync("OpenUploadFor", 2));
    }

    [Fact]
    public async Task An_upload_is_followed_by_the_next_delivery_that_is_due()
    {
        var crates = new Crates([Untouched(1), Untouched(2)]);
        await using var page = await OpenAsync("Admin", crates);
        await page.PressAsync("OpenUploadFor", 1);
        page.Set("podFile", new ChosenFile("sheet.jpg"));
        page.Set("podQuantity", 23m);

        var html = await page.PressAsync("SubmitPodAsync");

        Assert.Equal((1, 23m, "Driver"), Assert.Single(crates.Sent));
        Assert.Contains("Driver POD uploaded", html);
        Assert.Contains("Shop 1, invoice 15501, 23 crates. The merchandiser’s POD is still due.", html);
        Assert.Contains("Next: Shop 2", html);

        await page.PressAsync("OpenNext");
        Assert.Equal(2, page.Get("selectedPodTransactionId"));
    }

    [Fact]
    public async Task A_refused_upload_keeps_the_form_and_says_why()
    {
        await using var page = await OpenAsync("Admin", new Crates([Untouched(1)]) { Refusal = "The link dropped." });
        await page.PressAsync("OpenUploadFor", 1);
        page.Set("podFile", new ChosenFile("sheet.jpg"));

        Assert.Contains("The link dropped.", await page.PressAsync("SubmitPodAsync"));
        Assert.NotNull(page.Get("podFile"));
        Assert.Equal(1, page.Get("selectedPodTransactionId"));
    }

    /// <summary>The picker offers only the kinds that are taken. A file that is dropped has not been through it.</summary>
    [Theory]
    [InlineData("sheet.docx", 10, "sheet.docx: wrong file type")]
    [InlineData("sheet.pdf", 30_000_000, "sheet.pdf: larger than 20 MB")]
    public async Task A_file_the_server_would_refuse_is_not_taken(string name, long size, string says)
    {
        await using var page = await OpenAsync("Admin", [Untouched(1)]);
        await page.PressAsync("OpenUploadFor", 1);

        Assert.Contains(says, await page.PressAsync("OnPodFileSelected", Chosen(new ChosenFile(name, size))));
        Assert.Null(page.Get("podFile"));
    }

    // ── Several invoices ────────────────────────────────────────────────────

    [Fact]
    public async Task A_batch_is_matched_by_its_names_and_asks_only_for_what_they_do_not_say()
    {
        await using var page = await OpenAsync("Admin", [Untouched(1), DriverIn(2), Untouched(3)]);

        var html = await page.PressAsync("OnBulkPodFilesSelected", Chosen(
            new ChosenFile("15501_driver.jpg"),
            new ChosenFile("15502-merch.pdf"),
            new ChosenFile("15502_driver.pdf"),
            new ChosenFile("scan.jpg"),
            new ChosenFile("15503.jpg"),
            new ChosenFile("99999_driver.jpg"),
            new ChosenFile("notes.docx")));

        Assert.Equal(
        [
            "scan.jpg: Which invoice?",
            "15503.jpg: Driver or merch?",
            "99999_driver.jpg: Invoice not found",
            "notes.docx: Wrong file type",
            "15501_driver.jpg: Ready",
            "15502-merch.pdf: Ready",
            "15502_driver.pdf: Ready, has one"
        ], Files(page).Select(Describe));
        Assert.Contains("3 files ready", html);
        Assert.Contains("4 files need attention in the list", html);
        Assert.Contains("Upload 3 PODs", html);
    }

    [Fact]
    public async Task Answering_what_a_file_asks_makes_it_ready()
    {
        await using var page = await OpenAsync("Admin", [Untouched(1)]);
        await page.PressAsync("OnBulkPodFilesSelected", Chosen(new ChosenFile("scan.jpg")));
        var file = Assert.Single(Files(page));

        await page.PressAsync("SetBulkInvoiceAsync", file, "15501");
        Assert.Equal("scan.jpg: Driver or merch?", Describe(file));

        await page.PressAsync("SetBulkRoleAsync", file, "Merchandiser");
        Assert.Equal("scan.jpg: Ready", Describe(file));
        Assert.Equal(24m, Read(file, "Quantity"));
    }

    /// <summary>Someone who uploads for one side need not say in the file's name which it is.</summary>
    [Fact]
    public async Task A_drivers_batch_needs_only_the_invoice_number()
    {
        await using var page = await OpenAsync("Driver", [Untouched(1)]);

        await page.PressAsync("OnBulkPodFilesSelected", Chosen(new ChosenFile("15501.jpg")));

        Assert.Equal("15501.jpg: Ready", Describe(Assert.Single(Files(page))));
    }

    /// <summary>A driver who found no crates at the shop used to have the invoice's count sent for them.</summary>
    [Fact]
    public async Task No_crates_is_sent_as_none()
    {
        var crates = new Crates([Untouched(1), Untouched(2)]);
        await using var page = await OpenAsync("Admin", crates);
        await page.PressAsync("OnBulkPodFilesSelected", Chosen(new ChosenFile("15501_driver.jpg"), new ChosenFile("15502_driver.jpg")));
        await page.PressAsync("SetBulkQuantity", Files(page)[0], new ChangeEventArgs { Value = "0" });

        var html = await page.PressAsync("ExecuteBulkPodUploadAsync");

        Assert.Equal([(1, 0m, "Driver"), (2, 24m, "Driver")], crates.Sent);
        Assert.Contains("2 PODs uploaded", html);
        Assert.Contains("Clear the list", html);
    }

    [Fact]
    public async Task A_file_that_did_not_go_can_be_tried_again_and_the_rest_are_not_sent_twice()
    {
        var crates = new Crates([Untouched(1), Untouched(2)]) { Refusal = "The link dropped.", Refuses = 2 };
        await using var page = await OpenAsync("Admin", crates);
        await page.PressAsync("OnBulkPodFilesSelected", Chosen(new ChosenFile("15501_driver.jpg"), new ChosenFile("15502_driver.jpg")));

        await page.PressAsync("ExecuteBulkPodUploadAsync");
        Assert.Equal(["15501_driver.jpg: Uploaded", "15502_driver.jpg: The link dropped."], Files(page).Select(Describe));

        crates.Refusal = null;
        await page.PressAsync("CheckBulkFilesAsync", page.Get("crateBulkMappings")!);
        await page.PressAsync("ExecuteBulkPodUploadAsync");
        Assert.Equal([1, 2], crates.Sent.Select(sent => sent.Id));
    }

    [Fact]
    public async Task More_files_than_can_go_at_once_are_left_out_and_said()
    {
        await using var page = await OpenAsync("Admin", [Untouched(1)]);

        var html = await page.PressAsync("OnBulkPodFilesSelected",
            Chosen([.. Enumerable.Range(1, 103).Select(number => new ChosenFile($"15501_driver ({number}).jpg"))]));

        Assert.Equal(100, Files(page).Count);
        Assert.Contains("3 of the 103 files were left out: 100 can go at once.", html);
    }

    // ── Uploaded crate PODs ─────────────────────────────────────────────────

    /// <summary>On a slow line a document can arrive after another has been opened, and must not be shown as that one.</summary>
    [Fact]
    public async Task A_document_that_arrives_late_does_not_take_the_place_of_the_one_opened_after_it()
    {
        var browser = new Browser();
        await using var page = await OpenHistoryAsync("Admin", [BothIn(1)], [Pod(1, "Driver"), Pod(1, "Merchandiser")], browser);
        var (driver, merchandiser) = (AddressOf(Pod(1, "Driver")), AddressOf(Pod(1, "Merchandiser")));

        var first = page.PressAsync("OpenPodAsync", Pod(1, "Driver"));
        var second = page.PressAsync("OpenPodAsync", Pod(1, "Merchandiser"));
        browser.Arrives(merchandiser);
        await second;
        browser.Arrives(driver);
        await first;

        Assert.Equal($"blob:{merchandiser}", page.Get("previewUrl"));
        Assert.Contains($"src=\"blob:{merchandiser}\"", await page.DrawAsync());
        Assert.Equal([$"blob:{driver}"], browser.Released);
    }

    [Fact]
    public async Task A_side_with_no_pod_says_so_and_offers_the_upload()
    {
        await using var page = await OpenHistoryAsync("Admin", [DriverIn(1)], [Pod(1, "Driver", canPreview: false)]);

        await page.PressAsync("OpenPodAsync", Pod(1, "Driver"));
        var html = await page.PressAsync("ShowSideAsync", "Merchandiser");

        Assert.Contains("No merchandiser POD yet", html);
        Assert.Contains("href=\"/crates/pods?delivery=1&from=Merchandiser\"", html);
    }

    /// <summary>A driver is shown only their own PODs, and must not be told that the merchandiser has uploaded none.</summary>
    [Fact]
    public async Task A_pod_the_reader_may_not_open_is_not_called_missing()
    {
        await using var page = await OpenHistoryAsync("Driver", [BothIn(1)], [Pod(1, "Driver", canPreview: false)]);

        await page.PressAsync("OpenPodAsync", Pod(1, "Driver"));
        var html = await page.PressAsync("ShowSideAsync", "Merchandiser");

        Assert.Contains("The merchandiser counted 22 crates", html);
        Assert.DoesNotContain("No merchandiser POD yet", html);
        Assert.DoesNotContain("Upload the merchandiser POD", html);
    }

    [Fact]
    public async Task Coming_from_the_upload_page_opens_that_deliverys_pods()
    {
        await using var page = await Host<CratePodHistory>.OpenAsync("Admin",
            services =>
            {
                new Crates([BothIn(1), BothIn(2)]) { Pods = [Pod(1, "Driver", canPreview: false), Pod(2, "Driver", canPreview: false)] }.AddTo(services);
                services.AddSupplyValueFromQueryProvider();
                services.AddSingleton<NavigationManager>(new At("http://localhost/crates/pods/history?delivery=2"));
            });

        Assert.Contains("<h2>Shop 2</h2>", page.Html);
    }

    // ── What the pages are given ────────────────────────────────────────────

    private static CrateTransactionDto Untouched(int id) => new()
    {
        Id = id, TransactionType = "Invoice", InvoiceDocEntry = 100 + id, InvoiceDocNum = 15500 + id, ShopCardCode = $"SHP00{id}",
        ShopName = $"Shop {id}", ExpectedQuantity = 24, EffectiveDate = new DateTime(2026, 3, 10), Status = "PendingDriverPod"
    };

    private static CrateTransactionDto DriverIn(int id)
    {
        var delivery = Untouched(id);
        delivery.DriverQuantity = 24;
        delivery.HasDriverPod = delivery.HasDriverPodDocument = true;
        delivery.Status = "PendingMerchandiserPod";
        return delivery;
    }

    private static CrateTransactionDto BothIn(int id)
    {
        var delivery = DriverIn(id);
        delivery.MerchandiserQuantity = 22;
        delivery.HasMerchandiserPod = delivery.HasMerchandiserPodDocument = true;
        delivery.Status = "VariancePendingGrv";
        return delivery;
    }

    private static CratePodSubmissionDto Pod(int delivery, string role, bool canPreview = true) => new()
    {
        Id = delivery * 10 + role.Length, CrateTransactionId = delivery, InvoiceDocNum = 15500 + delivery, ShopCardCode = $"SHP00{delivery}",
        ShopName = $"Shop {delivery}", ExpectedQuantity = 24, Quantity = 24, SubmissionRole = role, SubmittedAt = new DateTime(2026, 3, 10),
        Attachments = [new DocumentAttachmentDto { Id = delivery * 10 + role.Length, FileName = $"{role}.jpg", MimeType = canPreview ? "image/jpeg" : "text/plain" }]
    };

    /// <summary>The site's own route to a document: the API's needs a token that the browser does not send.</summary>
    private static string AddressOf(CratePodSubmissionDto pod) => $"/download/crate-attachment/{pod.Attachments[0].Id}";

    private static Task<Host<CratePods>> OpenAsync(string role, List<CrateTransactionDto> deliveries) => OpenAsync(role, new Crates(deliveries));

    private static Task<Host<CratePods>> OpenAsync(string role, Crates crates) => Host<CratePods>.OpenAsync(role, crates.AddTo);

    private static Task<Host<CratePodHistory>> OpenHistoryAsync(
        string role, List<CrateTransactionDto> deliveries, List<CratePodSubmissionDto> pods, IJSRuntime? browser = null) =>
        Host<CratePodHistory>.OpenAsync(role, services =>
        {
            new Crates(deliveries) { Pods = pods }.AddTo(services);
            if (browser is not null) services.AddSingleton(browser);
        });

    private static int[] Listed(Host<CratePods> page) =>
        [.. ((IEnumerable<CrateTransactionDto>)page.Get("FilteredPodTransactions")!).Select(delivery => delivery.Id)];

    private static InputFileChangeEventArgs Chosen(params ChosenFile[] files) => new(files);

    /// <summary>The page's own list, whose rows are of a type only the page can name.</summary>
    private static List<object> Files(Host<CratePods> page) => [.. ((IEnumerable)page.Get("crateBulkMappings")!).Cast<object>()];

    private static object? Read(object file, string name) => file.GetType().GetProperty(name)!.GetValue(file);

    private static string Describe(object file) => $"{Read(file, "FileName")}: " + (
        Read(file, "Problem") ?? $"{Read(file, "Status")}{(Equals(Read(file, "HasExistingSubmission"), true) ? ", has one" : null)}");

    private sealed class ChosenFile(string name, long size = 1000) : IBrowserFile
    {
        public string Name => name;
        public DateTimeOffset LastModified => default;
        public long Size => size;
        public string ContentType => string.Empty;
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => Stream.Null;
    }

    /// <summary>The crate service, keeping what it was sent.</summary>
    private sealed class Crates(List<CrateTransactionDto> deliveries)
    {
        public List<CratePodSubmissionDto> Pods { get; init; } = [];

        public List<(int Id, decimal Quantity, string? Role)> Sent { get; } = [];

        /// <summary>Why uploads do not go: those of the delivery <see cref="Refuses" />, or all of them.</summary>
        public string? Refusal { get; set; }

        public int? Refuses { get; init; }

        public void AddTo(IServiceCollection services)
        {
            services.AddSingleton<BrowserUploads>();
            services.AddSingleton(StubProxy.Unused<IBusinessPartnerService>());
            services.AddSingleton(StubProxy.For<ICrateTrackingService>((method, args) => method.Name switch
            {
                nameof(ICrateTrackingService.GetTransactionsAsync) => Task.FromResult<List<CrateTransactionDto>?>([.. deliveries]),
                nameof(ICrateTrackingService.GetPodsAsync) => Task.FromResult<List<CratePodSubmissionDto>?>([.. Pods]),
                nameof(ICrateTrackingService.ValidateBulkCratePodsAsync) => Task.FromResult<BulkCratePodValidationResponse?>(new()
                {
                    Results = [.. ((IEnumerable<int>)args![0]!).Select(invoice => Find(invoice, (string)args[1]!))]
                }),
                nameof(ICrateTrackingService.UploadCratePodAsync) => Task.FromResult(Take((int)args![0]!, (decimal)args[1]!, (string?)args[3])),
                _ => null
            }));
        }

        private BulkCratePodValidationResult Find(int invoice, string role)
        {
            if (deliveries.FirstOrDefault(delivery => delivery.InvoiceDocNum == invoice) is not { } delivery)
            {
                return new() { InvoiceDocNum = invoice, ErrorMessage = $"Invoice #{invoice} was not found." };
            }

            var counted = role == "Driver" ? delivery.DriverQuantity : delivery.MerchandiserQuantity;
            return new()
            {
                InvoiceDocNum = invoice, CrateTransactionId = delivery.Id, ShopName = delivery.ShopName, Found = true, CanUpload = true,
                ExpectedQuantity = delivery.ExpectedQuantity, ExistingQuantity = counted, HasExistingSubmission = counted is not null
            };
        }

        private (bool, string, CratePodSubmissionDto?) Take(int id, decimal quantity, string? role)
        {
            if (Refusal is not null && (Refuses ?? id) == id) return (false, Refusal, null);
            Sent.Add((id, quantity, role));
            return (true, "The crate POD was uploaded.", null);
        }
    }

    private sealed class At : NavigationManager
    {
        public At(string address) => Initialize("http://localhost/", address);
    }

    /// <summary>A browser whose documents arrive when the test says.</summary>
    private sealed class Browser : IJSRuntime
    {
        private readonly Dictionary<string, TaskCompletionSource<object?>> _documents = [];

        public List<string> Released { get; } = [];

        public void Arrives(string document) => _documents[document].SetResult($"blob:{document}");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            var name = (string)args![0]!;
            if (identifier == "revokeObjectUrl")
            {
                Released.Add(name);
                return default!;
            }

            return (TValue)(await (_documents[name] = new()).Task)!;
        }
    }
}
