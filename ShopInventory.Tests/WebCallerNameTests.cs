using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Security;
using ShopInventory.Controllers;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.CreditNoteApprovals.Commands.AddApprovedCreditNote;
using ShopInventory.Features.CreditNoteApprovals.Commands.DecideCreditNoteApproval;
using ShopInventory.Features.Invoices.Commands.CreateInvoice;
using ShopInventory.Features.Invoices.Commands.FiscalizeInvoice;
using ShopInventory.Features.SapTransferApprovals.Commands.AddApprovedSapTransfer;
using ShopInventory.Features.SapTransferApprovals.Commands.DecideSapTransferApproval;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Who a request from the Web names: in a SAP approval remark, on the add that follows it, and on an
/// invoice's notifications and fiscal record.
/// </summary>
/// <remarks>
/// SAP records a decision taken here against ShopInventory's own SAP user, so the remark is the only
/// place SAP keeps the person's name. The controllers used to fill it from <c>User.Identity.Name</c>,
/// and the Web's integration key rides ahead of the user's token, so SAP read "Approved in
/// ShopInventory by MainIntegration" on every approval (requests 97300, 97400, 98500 and 99580,
/// November 2026). The invoice routes made the same mistake and targeted the cashier's "Invoice
/// Created" and fiscalised notifications at "MainIntegration". These tests run the real key and JWT
/// handlers to build the request, so the key's identity really does come first.
/// </remarks>
public sealed class WebCallerNameTests : IDisposable
{
    private const string KeyName = "ShopInventory.Web";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _options;

    public WebCallerNameTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        using var context = new ApplicationDbContext(_options);
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task A_credit_note_decision_from_the_web_names_the_signed_in_person_in_the_sap_remarks()
    {
        var approver = await AddUserAsync("tmoyo");
        var request = await WebRequestAsync(approver);
        var sent = new List<object>();

        var response = await new CreditNoteApprovalController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .Decide(97300, new CreditNoteApprovalDecisionRequestDto { Decision = "Approved", Remarks = "crates counted" }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(response);
        var command = Assert.IsType<DecideCreditNoteApprovalCommand>(Assert.Single(sent));
        Assert.Equal("tmoyo", command.Username);
        Assert.Equal(
            "Approved in ShopInventory by tmoyo: crates counted",
            DecideCreditNoteApprovalHandler.ComposeRemarks(command.Decision, command.Username, command.Remarks));
    }

    [Fact]
    public async Task A_sap_transfer_decision_from_the_web_names_the_signed_in_person_in_the_sap_remarks()
    {
        var approver = await AddUserAsync("rchikwanha");
        var request = await WebRequestAsync(approver);
        var sent = new List<object>();

        var response = await new SapTransferApprovalController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .Decide(41200, new SapTransferApprovalDecisionRequestDto { Decision = "NotApproved", Remarks = "wrong depot" }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(response);
        var command = Assert.IsType<DecideSapTransferApprovalCommand>(Assert.Single(sent));
        Assert.Equal("rchikwanha", command.Username);
        Assert.Equal(
            "NotApproved in ShopInventory by rchikwanha: wrong depot",
            DecideCreditNoteApprovalHandler.ComposeRemarks(command.Decision, command.Username, command.Remarks));
    }

    /// <summary>
    /// The add names nobody in SAP's remarks (those say who raised the draft, from SAP's own originator),
    /// but the name goes to the fiscal record and the audit row, which are this app's account of who did it.
    /// </summary>
    [Fact]
    public async Task Adding_an_approved_credit_note_from_the_web_is_recorded_under_the_signed_in_person()
    {
        var adder = await AddUserAsync("fdube");
        var request = await WebRequestAsync(adder);
        var sent = new List<object>();

        var response = await new CreditNoteApprovalController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .Add(97300, new AddApprovedCreditNoteRequestDto(), CancellationToken.None);

        Assert.IsType<OkObjectResult>(response);
        var command = Assert.IsType<AddApprovedCreditNoteCommand>(Assert.Single(sent));
        Assert.Equal(adder.Id, command.UserId);
        Assert.Equal("fdube", command.Username);
    }

    [Fact]
    public async Task Adding_an_approved_sap_transfer_from_the_web_is_recorded_under_the_signed_in_person()
    {
        var adder = await AddUserAsync("fdube");
        var request = await WebRequestAsync(adder);
        var sent = new List<object>();

        var response = await new SapTransferApprovalController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .Add(5510, new AddApprovedSapTransferRequestDto(), CancellationToken.None);

        Assert.IsType<OkObjectResult>(response);
        var command = Assert.IsType<AddApprovedSapTransferCommand>(Assert.Single(sent));
        Assert.Equal("fdube", command.Username);
    }

    /// <summary>
    /// A decision needs a person: the stage scope is read from their account. The key on its own is
    /// turned away before anything is sent, as it was before.
    /// </summary>
    [Fact]
    public async Task A_key_only_decision_is_refused_before_anything_reaches_sap()
    {
        var request = await KeyOnlyRequestAsync();
        var sent = new List<object>();

        var creditNote = await new CreditNoteApprovalController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .Decide(97300, new CreditNoteApprovalDecisionRequestDto { Decision = "Approved" }, CancellationToken.None);
        var transfer = await new SapTransferApprovalController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .Decide(41200, new SapTransferApprovalDecisionRequestDto { Decision = "Approved" }, CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(creditNote);
        Assert.IsType<UnauthorizedResult>(transfer);
        Assert.Empty(sent);
    }

    /// <summary>
    /// With no user behind the key, the name says so rather than printing the key's own name, which
    /// is what an approval by a person used to look like.
    /// </summary>
    [Fact]
    public async Task A_key_only_caller_is_named_as_an_integration_key_not_by_the_keys_name()
    {
        var request = await KeyOnlyRequestAsync();

        var name = await CallerAuditName.ResolveAsync(Reader(), request.User, CancellationToken.None);

        Assert.Equal(CallerAuditName.ServiceCaller, name);
        Assert.Equal(
            "Approved in ShopInventory by an integration key",
            DecideCreditNoteApprovalHandler.ComposeRemarks("Approved", name, null));
    }

    [Fact]
    public async Task A_web_request_whose_account_is_disabled_names_nobody_rather_than_the_key()
    {
        var gone = await AddUserAsync("left-the-company", isActive: false);
        var request = await WebRequestAsync(gone);

        var name = await CallerAuditName.ResolveAsync(Reader(), request.User, CancellationToken.None);

        Assert.Equal(CallerAuditName.Unknown, name);
    }

    // ── Invoices ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// The name on the command is who the "Invoice Created" and fiscalised notifications are targeted
    /// at, and the bell matches on it. With the key's name there, the cashier never saw either.
    /// </summary>
    [Fact]
    public async Task An_invoice_raised_on_the_web_is_raised_by_the_signed_in_person()
    {
        var cashier = await AddUserAsync("cnyathi");
        var request = await WebRequestAsync(cashier);
        var sent = new List<object>();

        await new InvoiceController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .CreateInvoice(new CreateInvoiceRequest { ClientRequestId = "web-1" }, cancellationToken: CancellationToken.None);

        var command = Assert.IsType<CreateInvoiceCommand>(Assert.Single(sent));
        Assert.Equal(cashier.Id, command.UserId);
        Assert.Equal("cnyathi", command.Username);
    }

    [Fact]
    public async Task An_invoice_fiscalised_from_the_web_is_recorded_under_the_signed_in_person()
    {
        var cashier = await AddUserAsync("cnyathi");
        var request = await WebRequestAsync(cashier);
        var sent = new List<object>();

        await new InvoiceController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .FiscalizeInvoice(7110, CancellationToken.None);

        var command = Assert.IsType<FiscalizeInvoiceCommand>(Assert.Single(sent));
        Assert.Equal("cnyathi", command.Username);
    }

    /// <summary>
    /// A till or integration calling with its key alone is still named by its key: there is no person
    /// to name, and the key's name says which till it was.
    /// </summary>
    [Fact]
    public async Task An_invoice_raised_with_the_key_alone_is_raised_by_the_key()
    {
        var request = await KeyOnlyRequestAsync();
        var sent = new List<object>();

        await new InvoiceController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .CreateInvoice(new CreateInvoiceRequest { ClientRequestId = "till-1" }, cancellationToken: CancellationToken.None);

        var command = Assert.IsType<CreateInvoiceCommand>(Assert.Single(sent));
        Assert.Null(command.UserId);
        Assert.Equal(KeyName, command.Username);
    }

    /// <summary>A token for an account that is gone names nobody, rather than falling back to the key.</summary>
    [Fact]
    public async Task An_invoice_raised_for_a_disabled_account_targets_nobody()
    {
        var gone = await AddUserAsync("left-the-company", isActive: false);
        var request = await WebRequestAsync(gone);
        var sent = new List<object>();

        await new InvoiceController(Recording(sent), Reader()) { ControllerContext = ContextFor(request) }
            .CreateInvoice(new CreateInvoiceRequest { ClientRequestId = "web-2" }, cancellationToken: CancellationToken.None);

        var command = Assert.IsType<CreateInvoiceCommand>(Assert.Single(sent));
        Assert.Null(command.Username);
    }

    // ── Harness ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The Web's key and the user's token on one request, through the real handlers. The first
    /// assertion is the shape of the bug: asked for its name, the request answers with the key's.
    /// </summary>
    private static async Task<HttpContext> WebRequestAsync(User account)
    {
        var request = await ApiKeyWithUserTokenPermissionTests.AuthenticateAsync(
            apiKey: ApiKeyWithUserTokenPermissionTests.WebApiKey,
            bearerToken: ApiKeyWithUserTokenPermissionTests.UserToken(account.Id, account.Role),
            users: StubProxy.Unused<IUserManagementService>());

        Assert.Equal(KeyName, request.User.Identity?.Name);
        Assert.Equal(account.Id, UserClaimReader.GetUserId(request.User));
        return request;
    }

    private static async Task<HttpContext> KeyOnlyRequestAsync()
    {
        var request = await ApiKeyWithUserTokenPermissionTests.AuthenticateAsync(
            apiKey: ApiKeyWithUserTokenPermissionTests.WebApiKey,
            bearerToken: null,
            users: StubProxy.Unused<IUserManagementService>());

        Assert.Equal(KeyName, request.User.Identity?.Name);
        Assert.Null(UserClaimReader.GetUserId(request.User));
        return request;
    }

    private ICallerAccountReader Reader() => new CallerAccountReader(new ApplicationDbContext(_options));

    private static ControllerContext ContextFor(HttpContext request) => new() { HttpContext = request };

    /// <summary>Remembers each command and answers it with an empty result of the right shape.</summary>
    private static IMediator Recording(List<object> sent) =>
        StubProxy.For<IMediator>((method, args) =>
        {
            if (method.Name != nameof(IMediator.Send))
                throw new InvalidOperationException($"Unexpected call to {method.Name}");

            var request = args![0]!;
            sent.Add(request);

            return request switch
            {
                DecideCreditNoteApprovalCommand => (object)Task.FromResult<ErrorOr<CreditNoteApprovalDecisionResultDto>>(new CreditNoteApprovalDecisionResultDto()),
                AddApprovedCreditNoteCommand => Task.FromResult<ErrorOr<AddApprovedCreditNoteResultDto>>(new AddApprovedCreditNoteResultDto()),
                DecideSapTransferApprovalCommand => Task.FromResult<ErrorOr<SapTransferApprovalDecisionResultDto>>(new SapTransferApprovalDecisionResultDto()),
                AddApprovedSapTransferCommand => Task.FromResult<ErrorOr<AddApprovedSapTransferResultDto>>(new AddApprovedSapTransferResultDto()),
                CreateInvoiceCommand => Task.FromResult<ErrorOr<InvoiceCreatedResponseDto>>(new InvoiceCreatedResponseDto()),
                FiscalizeInvoiceCommand => Task.FromResult<ErrorOr<FiscalizationResult>>(new FiscalizationResult()),
                _ => throw new InvalidOperationException($"No answer for {request.GetType().Name}")
            };
        });

    private async Task<User> AddUserAsync(string username, bool isActive = true)
    {
        await using var context = new ApplicationDbContext(_options);
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = username,
            Email = $"{username}@example.com",
            PasswordHash = "hash",
            Role = ApplicationRoles.Admin,
            IsActive = isActive
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user;
    }
}
