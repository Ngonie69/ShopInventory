using System.Net;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Uploading on /pods. A driver takes one photo at a time and the signal drops: photos have to add up, and one that
/// did not go has to be sent again without the ones that did, which would attach those twice.
/// </summary>
public sealed class PodUploadPageTests
{
    private const int DocNum = 661204;
    private const int DocEntry = 71;

    [Fact]
    public async Task Photos_taken_one_at_a_time_are_all_sent()
    {
        await using var page = await PodPage.OpenAsync();
        await page.LookUpAsync(DocNum);

        await page.ChooseAsync("OnPhotoTaken", "image.jpg");
        await page.ChooseAsync("OnPhotoTaken", "image.jpg");
        var ready = await page.ChooseAsync("OnFilesAdded", "note.pdf");

        Assert.Contains("3 files ready to send", ready);
        Assert.Contains("Photo 1", ready);
        Assert.Contains("Photo 2", ready);
        Assert.Contains("Upload 3 PODs", ready);

        var sent = await page.PressAsync("UploadPod");

        Assert.Equal(["image.jpg", "image.jpg", "note.pdf"], page.Sent.Select(upload => upload.File));
        Assert.All(page.Sent, upload => Assert.Equal((DocEntry, true), (upload.DocEntry, upload.OneOfSeveral)));
        Assert.Contains("All sent", sent);
        Assert.Contains("Attached to invoice 661204", sent);
        Assert.Equal(["3 file(s) for invoice #661204"], page.Audited);
    }

    /// <summary>That field names what it holds, so the last choice is the one that counts.</summary>
    [Fact]
    public async Task A_new_choice_in_the_desktops_file_field_replaces_the_last()
    {
        await using var page = await PodPage.OpenAsync();
        await page.LookUpAsync(DocNum);

        await page.ChooseAsync("OnFilesSelected", "wrong.jpg");
        await page.ChooseAsync("OnFilesSelected", "right.jpg");
        await page.PressAsync("UploadPod");

        Assert.Equal("right.jpg", Assert.Single(page.Sent).File);
        Assert.False(page.Sent[0].OneOfSeveral);
    }

    [Fact]
    public async Task Only_the_photo_that_did_not_go_is_sent_again()
    {
        await using var page = await PodPage.OpenAsync();
        await page.LookUpAsync(DocNum);
        await page.ChooseAsync("OnFilesAdded", "page-1.jpg", "page-2.jpg");
        page.Refuse["page-2.jpg"] = "the connection was lost";

        var partly = await page.PressAsync("UploadPod");

        Assert.Contains("1 sent, 1 not sent", partly);
        Assert.Contains("Not sent: the connection was lost", partly);
        Assert.Contains("aria-label=\"Retry page-2.jpg\"", partly);
        Assert.DoesNotContain("aria-label=\"Retry page-1.jpg\"", partly);
        Assert.DoesNotContain("aria-label=\"Remove page-1.jpg\"", partly);
        Assert.Contains("1 of 2 uploaded. Failed: page-2.jpg (the connection was lost)", partly);

        page.Refuse.Clear();
        var sent = await page.PressAsync("UploadPod");

        Assert.Equal(["page-1.jpg", "page-2.jpg", "page-2.jpg"], page.Sent.Select(upload => upload.File));
        // Still one of several: the API would otherwise take it for page 1 sent twice.
        Assert.True(page.Sent[^1].OneOfSeveral);
        Assert.Contains("All sent", sent);
        Assert.Equal(["1 file(s) for invoice #661204", "1 file(s) for invoice #661204"], page.Audited);
    }

    /// <summary>The API drops a POD that follows another on the same invoice within 15 seconds, unless it is told.</summary>
    [Fact]
    public async Task A_second_photo_for_an_invoice_that_was_just_uploaded_to_is_not_taken_for_the_first()
    {
        await using var page = await PodPage.OpenAsync();

        foreach (var photo in new[] { "first.jpg", "second.jpg" })
        {
            await page.LookUpAsync(DocNum);
            await page.ChooseAsync("OnPhotoTaken", photo);
            await page.PressAsync("UploadPod");
        }

        Assert.Equal([("first.jpg", false), ("second.jpg", true)], page.Sent.Select(upload => (upload.File, upload.OneOfSeveral)));
    }

    [Fact]
    public async Task A_file_that_is_too_large_is_not_sent_and_cannot_be_retried()
    {
        await using var page = await PodPage.OpenAsync();
        await page.LookUpAsync(DocNum);
        await page.ChooseAsync("OnFilesAdded", 21 * 1024 * 1024, "scan.pdf");

        var html = await page.PressAsync("UploadPod");

        Assert.Empty(page.Sent);
        Assert.Contains("Not sent: too large", html);
        Assert.DoesNotContain("Retry scan.pdf", html);
        Assert.Contains("Remove scan.pdf", html);
    }

    /// <summary>The form used to keep the first invoice, and would have sent the photos there.</summary>
    [Fact]
    public async Task Typing_another_number_lets_go_of_the_invoice_that_was_looked_up()
    {
        await using var page = await PodPage.OpenAsync();
        Assert.Contains("Hillside Superette", await page.LookUpAsync(DocNum));
        await page.ChooseAsync("OnFilesAdded", "page-1.jpg");

        page.Set("uploadDocNum", 661205);
        Assert.DoesNotContain("Hillside Superette", await page.PressAsync("ForgetOtherInvoice"));
        await page.PressAsync("UploadPod");

        Assert.Empty(page.Sent);
    }

    /// <summary>
    /// The POD dashboard and the upload report link to an invoice so that its POD can be uploaded. The list
    /// cannot say whether it has one: it finds an invoice number only where the API keeps a copy of that
    /// invoice, shows a driver only their own uploads, and matches other invoices and uploaders too.
    /// </summary>
    [Theory]
    [InlineData("Driver", 0, 0, true)]
    [InlineData("Driver", 2, 2, false)]
    [InlineData("Driver", 0, 2, false)]
    [InlineData("Driver", 2, 0, true)]
    [InlineData("Manager", 0, 0, false)]
    public async Task A_link_to_an_invoice_opens_the_upload_screen_when_it_has_no_pod(string role, int listed, int onInvoice, bool opens)
    {
        await using var page = await PodPage.OpenAsync(role, listed, onInvoice);
        page.Page.InitialDocNum = DocNum;

        var html = await page.FollowLinkAsync();

        Assert.Equal(opens, html.Contains("podx-up nmb-side is-open"));
    }

    [Fact]
    public async Task A_link_to_an_invoices_latest_pod_says_so_when_there_is_none()
    {
        await using var page = await PodPage.OpenAsync();
        page.Page.InitialDocNum = DocNum;
        page.Page.InitialViewLatest = true;

        var html = await page.FollowLinkAsync();

        Assert.Contains($"No POD upload was found for invoice #{DocNum}.", html);
        Assert.Contains("podx-up nmb-side is-open", html);
    }

    [Theory]
    [InlineData("Driver", true)]
    [InlineData("Manager", false)]
    public async Task Only_the_roles_that_upload_are_offered_it(string role, bool offered)
    {
        await using var page = await PodPage.OpenAsync(role, pods: 1);

        var html = await page.PressAsync("RefreshData");

        // The list is there either way, each row opening its POD.
        Assert.Contains("Open the POD for Hillside Superette, invoice 661204", html);
        Assert.Contains("Fleet 14", html);
        Assert.Equal(offered, html.Contains("podx-camera"));
        Assert.Equal(offered, html.Contains(">Upload POD</button>"));
        Assert.Equal(offered, html.Contains("aria-label=\"Delete note-0.jpg\""));
    }

    private sealed record Upload(int DocEntry, string File, bool OneOfSeveral);

    /// <summary>
    /// The page over an API that takes what it is given. A static renderer cannot click, so the handlers its
    /// controls are bound to are called by name, as in <see cref="CreditNoteApprovalAddPageTests"/>.
    /// </summary>
    private sealed class PodPage : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly CreditNoteApprovalAddPageTests.InteractivePageRenderer _renderer;
        private HtmlRootComponent _output;

        private PodPage(ClaimsPrincipal user, int pods, int onInvoice)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthorizationCore();
            services.AddSingleton(StubProxy.For<IPodService>((method, args) => method.Name switch
            {
                nameof(IPodService.UploadPodAsync) => Take(args!),
                nameof(IPodService.GetAllPodsAsync) => Task.FromResult<PodAttachmentListResponse?>(new()
                {
                    TotalCount = pods,
                    Items = [.. Enumerable.Range(0, pods).Select(i => new PodAttachmentItemDto
                    {
                        Id = i + 1, FileName = $"note-{i}.jpg", MimeType = "image/jpeg", CardName = "Hillside Superette",
                        InvoiceDocNum = DocNum, UploadedByUserName = "driver04", FleetNumber = "14", UploadedAt = DateTime.UtcNow
                    })]
                }),
                nameof(IPodService.GetInvoicePodsAsync) => Task.FromResult<DocumentAttachmentListResponse?>(new()
                {
                    TotalCount = onInvoice,
                    Attachments = [.. Enumerable.Range(0, onInvoice).Select(i => new DocumentAttachmentDto { Id = i + 1, FileName = $"note-{i}.jpg" })]
                }),
                _ => null
            }));
            services.AddSingleton(StubProxy.For<IInvoiceService>((_, args) => Task.FromResult<InvoiceDto?>(new()
            {
                DocEntry = DocEntry, DocNum = (int)args![0]!, CardCode = "HIL001", CardName = "Hillside Superette", DocTotal = 412m
            })));
            services.AddSingleton(StubProxy.For<IAuditService>((_, args) =>
            {
                Audited.Add($"{args![3]}");
                return Task.CompletedTask;
            }));
            services.AddSingleton<AuthenticationStateProvider>(new SignedIn(user));
            services.AddSingleton<NavigationManager>(new NoNavigation());
            services.AddSingleton(StubProxy.Unused<IJSRuntime>());
            services.AddSingleton(new BrowserUploads(NullLogger<BrowserUploads>.Instance));
            _services = services.BuildServiceProvider();
            _renderer = new CreditNoteApprovalAddPageTests.InteractivePageRenderer(_services);
        }

        public ProofOfDelivery Page { get; private set; } = null!;
        public List<Upload> Sent { get; } = [];
        public List<string> Audited { get; } = [];
        /// <summary>Files that do not arrive, and why.</summary>
        public Dictionary<string, string> Refuse { get; } = [];

        public static async Task<PodPage> OpenAsync(string role = "Driver", int pods = 0, int onInvoice = 0)
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "driver04"), new Claim(ClaimTypes.Role, role)], "Test"));
            var opened = new PodPage(user, pods, onInvoice);
            RenderFragment content = builder =>
            {
                builder.OpenComponent<ProofOfDelivery>(0);
                builder.AddComponentReferenceCapture(1, page => opened.Page = (ProofOfDelivery)page);
                builder.CloseComponent();
            };
            opened._output = await opened._renderer.Dispatcher.InvokeAsync(() => opened._renderer.BeginRenderingComponent(
                typeof(CascadingValue<Task<AuthenticationState>>),
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = Task.FromResult(new AuthenticationState(user)),
                    ["IsFixed"] = true,
                    ["ChildContent"] = content
                })));
            await opened._output.QuiescenceTask;
            return opened;
        }

        public Task<string> LookUpAsync(int docNum)
        {
            Set("uploadDocNum", docNum);
            return PressAsync("LookupInvoice");
        }

        public Task<string> ChooseAsync(string handler, params string[] files) => ChooseAsync(handler, 3, files);

        public Task<string> ChooseAsync(string handler, long size, params string[] files) =>
            PressAsync(handler, new InputFileChangeEventArgs([.. files.Select(name => new ChosenFile(name, size))]));

        /// <summary>Presses a control. The page is drawn again after it, as Blazor does after an event.</summary>
        public Task<string> PressAsync(string handler, params object[] args) => RunAsync(handler, drawAgain: true, args);

        /// <summary>
        /// Applies the link the page was opened with. That runs after the first render, where Blazor does not
        /// draw the page again, so what shows is only what the page itself asked to have drawn.
        /// </summary>
        public Task<string> FollowLinkAsync() => RunAsync("ApplyInitialNavigationAsync", drawAgain: false);

        private Task<string> RunAsync(string handler, bool drawAgain, params object[] args) => _renderer.Dispatcher.InvokeAsync(async () =>
        {
            var method = typeof(ProofOfDelivery).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"ProofOfDelivery.{handler} no longer exists.");
            if (method.Invoke(Page, args) is Task running) await running;
            if (drawAgain) typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Page, null);
            return WebUtility.HtmlDecode(_output.ToHtmlString());
        });

        public void Set(string field, object value) =>
            (typeof(ProofOfDelivery).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"ProofOfDelivery.{field} no longer exists.")).SetValue(Page, value);

        public async ValueTask DisposeAsync()
        {
            // Through the interface: Renderer's own member trips BL0006.
            await ((IAsyncDisposable)_renderer).DisposeAsync();
            await _services.DisposeAsync();
        }

        private Task<(bool Success, string Message, DocumentAttachmentDto? Attachment)> Take(object?[] args)
        {
            var file = (string)args[2]!;
            Sent.Add(new Upload((int)args[0]!, file, (bool)args[6]!));
            return Task.FromResult<(bool, string, DocumentAttachmentDto?)>(
                Refuse.TryGetValue(file, out var reason) ? (false, reason, null) : (true, "POD uploaded successfully", null));
        }
    }

    private sealed class ChosenFile(string name, long size) : IBrowserFile
    {
        public string Name => name;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => size;
        public string ContentType => name.EndsWith(".pdf") ? "application/pdf" : "image/jpeg";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => new MemoryStream([1, 2, 3]);
    }

    private sealed class SignedIn(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }

    private sealed class NoNavigation : NavigationManager
    {
        public NoNavigation() => Initialize("http://localhost/", "http://localhost/pods");
    }
}
