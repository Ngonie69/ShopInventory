using System.Text.RegularExpressions;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.AssignmentPhonePageTests;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// The admin and system pages on a phone, where the panels a desktop stands side by side take turns: which one is
/// showing, what brings another up, and what must not happen to the ones that are out of sight.
/// </summary>
public sealed class AdminPhonePageTests
{
    // ── The WhatsApp inbox ──────────────────────────────────────────────────

    /// <summary>
    /// A phone's new chat hides the thread that was open. Sent there, a message with no number would reach a customer
    /// the person writing it cannot see.
    /// </summary>
    [Fact]
    public async Task A_new_chat_on_a_phone_never_goes_to_the_thread_that_was_open()
    {
        var sent = new List<string>();
        await using var page = await OpenInboxAsync(sent, () => [Received(1, "263770000002@c.us")]);

        var html = await page.PressAsync("StartNewChatOnPhone");
        page.Set("composeText", "Your order is on the van.");
        await page.PressAsync("SendComposeAsync");

        Assert.Contains("is-new", RootClasses(html, "wac"));
        Assert.Contains("Enter the number this message is for.", html);
        Assert.Empty(sent);

        page.Set("composeRecipient", "263771234567");
        await page.PressAsync("SendComposeAsync");

        Assert.Equal("263771234567@c.us", Assert.Single(sent));
    }

    /// <summary>The same composer on a desktop shows the thread, and closing the number field goes back to it.</summary>
    [Fact]
    public async Task The_open_thread_is_still_answered_where_it_is_on_screen()
    {
        var sent = new List<string>();
        await using var page = await OpenInboxAsync(sent, () => [Received(1, "263770000002@c.us")]);

        page.Set("composeText", "Your order is on the van.");
        await page.PressAsync("SendComposeAsync");

        Assert.Equal("263770000002@c.us", Assert.Single(sent));
    }

    /// <summary>Behind the list nobody is reading the thread, so what arrives in it has to be counted.</summary>
    [Fact]
    public async Task A_message_that_arrives_after_going_back_to_the_chats_stays_unread()
    {
        List<WhatsAppInboxItemModel> messages = [Received(1, "263770000002@c.us")];
        await using var page = await OpenInboxAsync([], () => messages);

        Assert.Contains("is-conversation", RootClasses(await page.PressAsync("SelectThreadAsync", page.Get("selectedThreadKey")!), "wac"));
        messages = [.. messages, Received(2, "263770000002@c.us")];
        await page.PressAsync("LoadAsync", false);
        Assert.Equal(0, page.Get("UnreadThreadCount"));

        Assert.Contains("is-chats", RootClasses(await page.PressAsync("BackToChatsOnPhone"), "wac"));
        messages = [.. messages, Received(3, "263770000002@c.us")];
        await page.PressAsync("LoadAsync", false);
        Assert.Equal(1, page.Get("UnreadThreadCount"));

        await page.PressAsync("SelectThreadAsync", page.Get("selectedThreadKey")!);
        Assert.Equal(0, page.Get("UnreadThreadCount"));
    }

    // ── The approval process ────────────────────────────────────────────────

    /// <summary>The editor lies over the list: a tap opens it, and every way out of it has to give the list back.</summary>
    [Theory]
    [InlineData("CancelStage")]
    [InlineData("SaveStageAsync")]
    [InlineData("DeleteStageAsync")]
    public async Task An_approval_stage_opens_over_the_list_and_leaves_when_it_is_done_with(string leave)
    {
        await using var page = await OpenApprovalsAsync(saves: true);
        Assert.False(EditorIsOpen(page.Html));

        Assert.True(EditorIsOpen(await page.PressAsync("EditStage", Stage)));

        Assert.False(EditorIsOpen(await page.PressAsync(leave)));
    }

    /// <summary>Gone back to the list, the person would think it was saved.</summary>
    [Fact]
    public async Task A_stage_that_was_refused_stays_open_and_says_why()
    {
        await using var page = await OpenApprovalsAsync(saves: false);
        await page.PressAsync("EditStage", Stage);

        var html = await page.PressAsync("SaveStageAsync");

        Assert.True(EditorIsOpen(html));
        Assert.Contains("The stage is in use.", Editor(html));
    }

    // ── Portal accounts ─────────────────────────────────────────────────────

    /// <summary>With another account left the list stays, and a panel still open over it would be empty, with no way back.</summary>
    [Fact]
    public async Task A_portal_account_opens_over_the_list_and_closes_once_it_is_deleted()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var database = new DbContextOptionsBuilder<WebAppDbContext>().UseSqlite(connection).Options;
        var account = new CustomerPortalUser { CardCode = "HIL004", CardName = "Hillside Superette", Email = "accounts@example.com", PasswordHash = "x" };
        await using (var db = new WebAppDbContext(database))
        {
            db.Database.EnsureCreated();
            db.Add(account);
            db.Add(new CustomerPortalUser { CardCode = "COR200", CardName = "Corner Deli and Bakery", Email = "buyer@example.com", PasswordHash = "x" });
            await db.SaveChangesAsync();
        }

        await using var page = await Host<CustomerPortalManagement>.OpenAsync("Admin", services =>
        {
            services.AddSingleton<IDbContextFactory<WebAppDbContext>>(new Databases(database));
            services.AddSingleton(StubProxy.Unused<ICustomerLinkedAccountService>());
        });
        Assert.Contains("aria-label=\"Open Hillside Superette\"", page.Html);
        Assert.False(EditorIsOpen(page.Html));

        Assert.True(EditorIsOpen(await page.PressAsync("SelectAccount", account)));

        var html = await page.PressAsync("DeleteAccount");
        Assert.False(EditorIsOpen(html));
        Assert.Contains("aria-label=\"Open Corner Deli and Bakery\"", html);
        Assert.Contains("Portal account HIL004 deleted.", html);
    }

    // ── One part of a page at a time ────────────────────────────────────────

    /// <summary>What a phone is not showing is left to wider screens, never dropped: a desktop shows it all at once.</summary>
    [Theory]
    [InlineData("queue")]
    [InlineData("causes")]
    [InlineData("figures")]
    public async Task The_exception_centre_shows_the_part_whose_tab_is_pressed(string view)
    {
        await using var page = await OpenExceptionsAsync();
        page.Set("phoneView", view);

        var html = await page.DrawAsync();

        Assert.Equal(view, PressedTab(html), ignoreCase: true);
        Assert.Equal(view != "queue", Part(html, "Work queue").Contains("nmb-wide"));
        Assert.Equal(view != "causes", Part(html, "Root causes").Contains("nmb-wide"));
    }

    /// <summary>The figures at the top and a root cause both choose what the queue holds, so they have to show it.</summary>
    [Fact]
    public async Task Choosing_what_to_look_at_brings_the_queue_up()
    {
        await using var page = await OpenExceptionsAsync();

        page.Set("phoneView", "figures");
        Assert.Equal("Queue", PressedTab(await page.PressAsync("SetPreset", "Stalled")));

        page.Set("phoneView", "causes");
        Assert.Equal("Queue", PressedTab(await page.PressAsync("FocusCluster", "NEGATIVE_STOCK")));

        // Pressed again it lets go of the cause, and the person stays where they are.
        page.Set("phoneView", "causes");
        Assert.Equal("Causes", PressedTab(await page.PressAsync("FocusCluster", "NEGATIVE_STOCK")));
    }

    /// <summary>The slice stands beside the Filters button in plain sight, so Clear in the sheet leaves it be.</summary>
    [Fact]
    public async Task Clearing_the_exception_filters_leaves_the_slice_that_was_chosen()
    {
        await using var page = await OpenExceptionsAsync();
        await page.PressAsync("SetPreset", "Stalled");
        page.Set("selectedSource", "InvoiceQueue");
        page.Set("selectedFamily", "Stock");
        Assert.Equal(2, page.Get("ActiveSheetFilters"));

        await page.PressAsync("ClearSheetFilters");

        Assert.Equal(0, page.Get("ActiveSheetFilters"));
        Assert.Equal("Stalled", page.Get("preset"));
    }

    // ── Dialogs drawn outside their page, and fiscalisation ─────────────────

    /// <summary>
    /// The bulk confirmation and the page beside it: outside .fcx none of the page's own colours resolve, and the
    /// sheet that asks before receipts are filed with ZIMRA had no ground behind its words at any width.
    /// </summary>
    [Fact]
    public void Everything_the_fiscalisation_page_draws_outside_itself_has_its_colours()
    {
        var css = Sheet("fiscal-console.css");
        var palette = Regex.Match(css, @"(?<selector>[^{}]*)\{[^{}]*--fcx-surface:\s*var\(--noct-surface\)", RegexOptions.Singleline).Groups["selector"].Value;

        Assert.Contains(".fcx-scrim", palette);
        Assert.Matches(@"\.fcx-modal \{[^}]*background: var\(--fcx-surface\)", css);
    }

    /// <summary>
    /// A portal dialog may be longer than the window. Its row has to stop at the window's height or the buttons are
    /// below the fold, and what is in the body has to keep its own height or the list in it is squeezed to a line.
    /// </summary>
    [Fact]
    public void A_long_portal_dialog_scrolls_its_body_and_keeps_its_buttons()
    {
        var css = Sheet("customer-portal-accounts.css");

        Assert.Matches(@"(?m)^\.cpa-modal \{[^}]*grid-template-rows: minmax\(0, 1fr\);", css);
        Assert.Matches(@"(?m)^\.cpa-dialog-body \{[^}]*overflow-y: auto;", css);
        Assert.Matches(@"(?m)^\.cpa-dialog-body > \* \{\s*flex: none;", css);
    }

    /// <summary>What the Filters button says is set: only what is folded away behind it.</summary>
    [Fact]
    public async Task The_fiscalisation_filters_are_counted()
    {
        await using var page = await Host<FiscalisationConsole>.OpenAsync("Admin", services =>
        {
            services.AddSingleton(StubProxy.For<IFiscalisationConsoleService>((method, _) => EmptyAnswer(method.ReturnType)));
            services.AddSingleton(StubProxy.For<IAuditService>((_, _) => Task.CompletedTask));
            services.AddSingleton(StubProxy.Unused<ISnackbar>());
        });
        Assert.Equal(0, page.Get("ActiveQueueFilters"));

        page.Set("deviceFilter", "10004");
        page.Set("fromDate", new DateTime(2026, 12, 1));

        Assert.Equal(2, page.Get("ActiveQueueFilters"));
    }

    // ── Made-up pages ───────────────────────────────────────────────────────

    private static readonly ApprovalStageDefinitionModel Stage = new()
    {
        Id = Guid.Parse("5a3f0d52-0000-4000-8000-000000000001"), Name = "Depot Acceptance", AuthorizerRoles = ["DepotController"]
    };

    private static WhatsAppInboxItemModel Received(int id, string chat) => new()
    {
        Id = id, EventType = "message.received", SessionName = "customer-documents", MessageId = $"M{id}", ChatId = chat,
        SenderNumber = chat[..chat.IndexOf('@')], SenderDisplayName = "Harbour Street Vending", MessageType = "text", Direction = "inbound",
        TextBody = $"Message {id}", OccurredAtUtc = new DateTime(2026, 12, 31, 7, id, 0, DateTimeKind.Utc), ReceivedAtUtc = new DateTime(2026, 12, 31, 7, id, 0, DateTimeKind.Utc)
    };

    /// <param name="sent">Takes the chat each message was sent to.</param>
    /// <param name="messages">What the inbox holds when it is asked.</param>
    private static Task<Host<WhatsAppInbox>> OpenInboxAsync(List<string> sent, Func<List<WhatsAppInboxItemModel>> messages)
    {
        return Host<WhatsAppInbox>.OpenAsync("Admin", services => services.AddSingleton(StubProxy.For<IWhatsAppAdminService>((method, args) => method.Name switch
        {
            nameof(IWhatsAppAdminService.GetHealthAsync) => Task.FromResult(new WhatsAppHealthModel { Status = "ok" }),
            nameof(IWhatsAppAdminService.GetSessionsAsync) => Task.FromResult<List<WhatsAppSessionModel>>([new() { Id = "S1", Name = "customer-documents", Status = "ready" }]),
            nameof(IWhatsAppAdminService.GetInboxAsync) => Task.FromResult(new WhatsAppInboxResponseModel { Page = 1, PageSize = 50, Messages = messages() }),
            nameof(IWhatsAppAdminService.TryGetSessionQrCodeAsync) => Task.FromResult<WhatsAppQrCodeModel?>(null),
            nameof(IWhatsAppAdminService.TryGetSessionWebhookAsync) => Task.FromResult<WhatsAppWebhookStatusModel?>(null),
            nameof(IWhatsAppAdminService.SendTextAsync) => Send((string)args![1]!),
            _ => null
        })));

        Task<WhatsAppMessageDispatchModel> Send(string chat)
        {
            sent.Add(chat);
            return Task.FromResult(new WhatsAppMessageDispatchModel { MessageId = "M9" });
        }
    }

    private static Task<Host<ApprovalProcessSetup>> OpenApprovalsAsync(bool saves) => Host<ApprovalProcessSetup>.OpenAsync("Admin", services =>
    {
        services.AddSingleton(StubProxy.For<IApprovalProcessService>((method, _) => method.Name switch
        {
            nameof(IApprovalProcessService.GetStagesAsync) => Task.FromResult<List<ApprovalStageDefinitionModel>>([Stage]),
            nameof(IApprovalProcessService.GetTemplatesAsync) => Task.FromResult<List<ApprovalTemplateDefinitionModel>>([]),
            nameof(IApprovalProcessService.SaveStageAsync) => Task.FromResult<(bool, string, ApprovalStageDefinitionModel?)>(
                saves ? (true, "Stage saved.", Stage) : (false, "The stage is in use.", null)),
            nameof(IApprovalProcessService.DeleteStageAsync) => Task.FromResult((true, "Stage deleted.")),
            _ => null
        }));
        services.AddSingleton(StubProxy.For<IUserManagementService>((method, _) => method.Name switch
        {
            nameof(IUserManagementService.GetUsersAsync) => Task.FromResult(new UserListResponse()),
            nameof(IUserManagementService.GetRolesAsync) => Task.FromResult<List<string>>(["Admin", "DepotController"]),
            _ => null
        }));
        services.AddSingleton(Nothing<IMasterDataCacheService>());
    });

    /// <summary>The page reads its figures once a browser is there, which a test has not got: they are put in its place.</summary>
    private static async Task<Host<ExceptionCenter>> OpenExceptionsAsync()
    {
        var page = await Host<ExceptionCenter>.OpenAsync("Admin", services =>
        {
            services.AddSingleton(StubProxy.Unused<IMediator>());
            services.AddSingleton(StubProxy.Unused<IAuditService>());
            // For the health banner, which stands at the top of the page.
            services.AddSingleton(StubProxy.For<ISystemHealthService>((_, _) => Task.FromResult<SystemHealthApiResponse?>(null)));
        });
        page.Set("dashboard", new ExceptionCenterDashboardModel
        {
            TotalItemCount = 1,
            Items = [new() { Source = "InvoiceQueue", ItemKey = "1", Reference = "INV61178", Family = "Stock" }],
            Clusters = [new() { Signature = "NEGATIVE_STOCK", Label = "Not enough stock in SAP" }]
        });
        page.Set("isLoading", false);
        await page.DrawAsync();
        return page;
    }

    private static string RootClasses(string html, string root) => Regex.Match(html, $"<div class=\"({root} nmb-page[^\"]*)\"").Groups[1].Value;

    private static string Editor(string html)
    {
        var at = html.IndexOf("nmb-side", StringComparison.Ordinal);
        Assert.True(at >= 0, "The page has no panel for a phone to open.");
        return html[at..];
    }

    private static bool EditorIsOpen(string html) => Regex.IsMatch(html, "class=\"[^\"]*\\bnmb-side\\b[^\"]*\\bis-open\\b");

    /// <summary>The opening tag of the nearest section or div with a class of its own above these words.</summary>
    private static string Part(string html, string says)
    {
        var at = html.IndexOf($">{says}", StringComparison.Ordinal);
        Assert.True(at >= 0, $"Nothing on the page says \"{says}\".");
        var start = html.LastIndexOf("<section", at, StringComparison.Ordinal);
        return html[start..html.IndexOf('>', start)];
    }

    private static object? EmptyAnswer(Type task)
    {
        if (!task.IsGenericType) return Task.CompletedTask;
        var answer = task.GetGenericArguments()[0];
        var value = answer.GetConstructor(Type.EmptyTypes) is null ? null : Activator.CreateInstance(answer);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(answer).Invoke(null, [value]);
    }

    private static string Sheet(string name)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "ShopInventory.Web", "wwwroot"))) folder = folder.Parent;
        return File.ReadAllText(Path.Combine(folder!.FullName, "ShopInventory.Web", "wwwroot", "css", name)).ReplaceLineEndings("\n");
    }

    private sealed class Databases(DbContextOptions<WebAppDbContext> options) : IDbContextFactory<WebAppDbContext>
    {
        public WebAppDbContext CreateDbContext() => new(options);
    }
}
