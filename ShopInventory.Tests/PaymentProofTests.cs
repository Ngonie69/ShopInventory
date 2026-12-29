using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Blazored.LocalStorage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// /payments/create requires a proof of payment, which can only be attached once SAP has the payment. When that
/// failed, or SAP was down and the payment was queued, the page reported plain success and the proof was gone.
/// </summary>
public sealed class PaymentProofTests
{
    private const string Created = """{"message":"ok","payment":{"docEntry":71,"docNum":5012,"cardName":"Sample Customer","docTotal":150}}""";
    private const string Queued = """{"message":"queued","payment":null,"wasQueued":true,"queueExternalReference":"API-PAY-1"}""";
    private const string NotAttached = ", but its proof of payment is not attached.";
    private const string Attach71 = "POST /api/incomingpayment/71/attachment";

    [Fact]
    public async Task A_proof_that_was_refused_is_tried_again_without_a_second_payment()
    {
        var api = new FakeApi { Payment = Created, Attachment = (HttpStatusCode.ServiceUnavailable, """{"detail":"The store could not be reached."}""") };
        await using var page = await PaymentPage.OpenAsync(api);

        var refused = await page.PressAsync("SubmitPayment");

        Assert.Contains("Payment #5012 for Sample Customer (150.00) is created" + NotAttached, refused);
        Assert.Matches(@"The store could not be reached\.\s+Do not enter the payment again\.", refused);
        Assert.Contains("proof.jpg", refused);
        Assert.DoesNotContain("created successfully", refused);
        Assert.DoesNotContain("Create payment", refused);

        api.Attachment = (HttpStatusCode.Created, "{}");
        var attached = await page.PressAsync("RetryProof");

        Assert.Contains("Payment #5012 for Sample Customer (150.00) now has its proof of payment attached.", attached);
        Assert.DoesNotContain(NotAttached, attached);
        Assert.Contains("Create payment", attached);
        Assert.Equal(["POST /api/incomingpayment", Attach71, Attach71], api.Calls);
    }

    [Fact]
    public async Task A_payment_whose_proof_is_attached_at_once_is_reported_as_before()
    {
        var api = new FakeApi { Payment = Created };
        await using var page = await PaymentPage.OpenAsync(api);

        var html = await page.PressAsync("SubmitPayment");

        Assert.Contains("Payment #5012 created successfully! Total: 150.00", html);
        Assert.DoesNotContain(NotAttached, html);
        Assert.Contains("Create payment", html);
        Assert.Equal(["POST /api/incomingpayment", Attach71], api.Calls);
    }

    [Fact]
    public async Task A_queued_payment_gets_its_proof_once_it_is_in_SAP()
    {
        var api = new FakeApi { Payment = Queued, Queue = """{"status":"Pending"}""" };
        await using var page = await PaymentPage.OpenAsync(api);

        var waiting = await page.PressAsync("SubmitPayment");

        Assert.Contains("The payment for ZZT001 (150.00) is saved" + NotAttached, waiting);
        Assert.Contains("SAP cannot be reached", waiting);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(waiting, "Do not enter the payment again."));
        Assert.DoesNotContain(api.Calls, call => call.EndsWith("/attachment"));

        api.Queue = """{"status":"Completed","sapDocEntry":"71","sapDocNum":5012}""";
        var attached = await page.PressAsync("RetryProof");

        Assert.Contains("Payment #5012 for ZZT001 (150.00) now has its proof of payment attached.", attached);
        Assert.Equal(Attach71, api.Calls[^1]);
        Assert.Single(api.Calls, "POST /api/incomingpayment");
    }

    [Fact]
    public async Task Leaving_a_payment_without_its_proof_is_said_and_audited()
    {
        var api = new FakeApi { Payment = Created, Attachment = (HttpStatusCode.InternalServerError, "") };
        await using var page = await PaymentPage.OpenAsync(api);
        await page.PressAsync("SubmitPayment");

        var html = await page.PressAsync("LeaveWithoutProof");

        Assert.Contains("Payment #5012 for Sample Customer (150.00) was left without its proof of payment.", html);
        Assert.Contains("Create payment", html);
        Assert.Contains("5012: Left without its proof of payment", page.Audited);
    }

    [Theory]
    [InlineData("Cancelled", "Ask an administrator whether to enter it again.")]
    [InlineData("RequiresReview", "do not enter it again. No such account")]
    [InlineData("Failed", "try again in a few minutes. Do not enter the payment again.")]
    public async Task A_queued_payment_that_is_not_in_SAP_says_why(string status, string reason)
    {
        var api = new FakeApi { Queue = $$"""{"status":"{{status}}","lastError":"No such account"}""" };
        var payment = new PaymentAwaitingProof(0, 0, "API-PAY-1", "Sample Customer", 150m);

        var (same, problem) = await api.Service().FindQueuedPaymentAsync(payment);

        Assert.Equal(payment, same);
        Assert.Contains(reason, problem);
    }

    [Fact]
    public async Task A_proof_that_never_left_the_phone_says_why()
    {
        var api = new FakeApi();
        var file = new BrowserUploadStream(3, _ => throw new BrowserUploadException("the connection was lost"));

        var (attached, message) = await api.Service().UploadPaymentAttachmentAsync(71, file, "proof.jpg", "image/jpeg");

        Assert.False(attached);
        Assert.Equal("The connection was lost.", message);
        Assert.Empty(api.Calls);
    }

    /// <summary>A phone may reload the page before the proof is attached.</summary>
    [Fact]
    public void A_payment_awaiting_its_proof_survives_a_reload()
    {
        var payment = new PaymentAwaitingProof(71, 5012, null, "Sample Customer", 150m);
        var draft = new CreateIncomingPayment.PaymentDraft { AwaitingProof = payment };
        var now = DateTimeOffset.UtcNow;

        var restored = FormDraft.TryRestore<CreateIncomingPayment.PaymentDraft>(
            FormDraft.Serialize(draft, now), now, FormDraft.DefaultMaxAge);

        Assert.False(draft.IsEmpty);
        Assert.Equal(payment, restored!.State.AwaitingProof);
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public string Payment { get; set; } = "{}";
        public string Queue { get; set; } = "{}";
        public (HttpStatusCode Status, string Body) Attachment { get; set; } = (HttpStatusCode.Created, "{}");

        public PaymentService Service() => new(
            new HttpClient(this) { BaseAddress = new Uri("http://localhost:5106/") },
            StubProxy.Unused<IIncomingPaymentCacheService>(),
            NullLogger<PaymentService>.Instance);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add($"{request.Method} {path}");
            var (status, body) =
                path.EndsWith("/attachment") ? Attachment
                : path.Contains("/queue/") ? (HttpStatusCode.OK, Queue)
                : (HttpStatusCode.Created, Payment);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// The page with a payment entered and a proof chosen. A static renderer cannot click, so the handlers its
    /// buttons are bound to are called by name, as in <see cref="CreditNoteApprovalAddPageTests"/>.
    /// </summary>
    private sealed class PaymentPage : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly CreditNoteApprovalAddPageTests.InteractivePageRenderer _renderer;
        private CreateIncomingPayment _page = null!;
        private HtmlRootComponent _output;

        private PaymentPage(FakeApi api)
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "cashier")], "Test"));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IPaymentService>(api.Service());
            services.AddSingleton(StubProxy.For<IBusinessPartnerService>((_, _) =>
                Task.FromResult<BusinessPartnerListResponse?>(new BusinessPartnerListResponse())));
            services.AddSingleton(StubProxy.For<IAppSettingsService>((_, _) => Task.FromResult<string?>(null)));
            services.AddSingleton(StubProxy.Unused<IDbContextFactory<WebAppDbContext>>());
            services.AddSingleton<NavigationManager>(new NoNavigation());
            services.AddSingleton(StubProxy.Unused<IAppSettingsProvider>());
            services.AddSingleton(StubProxy.For<IAuditService>((_, args) =>
            {
                Audited.Add($"{args![2]}: {(args.Length > 3 ? args[3] : null)}");
                return Task.CompletedTask;
            }));
            services.AddSingleton<AuthenticationStateProvider>(new SignedIn(user));
            services.AddSingleton(StubProxy.Unused<ILocalStorageService>());
            services.AddSingleton(StubProxy.Unused<IJSRuntime>());
            services.AddSingleton(new BrowserUploads(NullLogger<BrowserUploads>.Instance));
            _services = services.BuildServiceProvider();
            _renderer = new CreditNoteApprovalAddPageTests.InteractivePageRenderer(_services);
        }

        public List<string> Audited { get; } = [];

        public static async Task<PaymentPage> OpenAsync(FakeApi api)
        {
            var opened = new PaymentPage(api);
            opened._output = await opened._renderer.Dispatcher.InvokeAsync(() =>
                opened._renderer.BeginRenderingComponent(typeof(Host), ParameterView.FromDictionary(
                    new Dictionary<string, object?> { [nameof(Host.Opened)] = (Action<CreateIncomingPayment>)(page => opened._page = page) })));
            await opened._output.QuiescenceTask;

            opened.Set("bpSearchTerm", "ZZT001");
            opened.Set("cashSum", 150m);
            opened.Set("paymentAttachment", new Photo());
            return opened;
        }

        public Task<string> PressAsync(string handler) => _renderer.Dispatcher.InvokeAsync(async () =>
        {
            var method = typeof(CreateIncomingPayment).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"CreateIncomingPayment.{handler} no longer exists.");
            await (Task)method.Invoke(_page, null)!;
            typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_page, null);
            return WebUtility.HtmlDecode(_output.ToHtmlString());
        });

        public async ValueTask DisposeAsync()
        {
            // Through the interface: Renderer's own member trips BL0006.
            await ((IAsyncDisposable)_renderer).DisposeAsync();
            await _services.DisposeAsync();
        }

        private void Set(string field, object value) =>
            (typeof(CreateIncomingPayment).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"CreateIncomingPayment.{field} no longer exists.")).SetValue(_page, value);
    }

    private sealed class Host : ComponentBase
    {
        [Parameter] public Action<CreateIncomingPayment> Opened { get; set; } = null!;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CreateIncomingPayment>(0);
            builder.AddComponentReferenceCapture(1, page => Opened((CreateIncomingPayment)page));
            builder.CloseComponent();
        }
    }

    private sealed class Photo : IBrowserFile
    {
        public string Name => "proof.jpg";
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => 3;
        public string ContentType => "image/jpeg";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => new MemoryStream([1, 2, 3]);
    }

    private sealed class SignedIn(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }

    private sealed class NoNavigation : NavigationManager
    {
        public NoNavigation() => Initialize("http://localhost/", "http://localhost/payments/create");
    }
}
