// Mirrors ShopInventory/Features/RepBudgets: the report, the budget setup, a read workbook, the email schedule
// and a send's result — and the calls that fetch them. Nullability matches the API exactly.

using System.Globalization;
using System.Text;
using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.RepBudgets;

public static class RepBudgetApi
{
    public const string Base = "api/rep-budgets";

    public static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

public sealed record RepBudgetReport(
    DateTime Month,
    DateTime AsOf,
    int DaysInMonth,
    int DaysElapsed,
    int DaysRemaining,
    bool IsFinal,
    DateTime PreviousMonth,
    List<RepBudgetRepRow> Reps,
    RepBudgetFigures Total,
    int StoresWithoutCustomer,
    DateTime GeneratedAtUtc);

public sealed record RepBudgetRepRow(Guid? UserId, string Name, string? Email, List<RepBudgetChainRow> Chains, RepBudgetFigures Total);

public sealed record RepBudgetChainRow(int Id, string Name, List<RepBudgetStoreRow> Stores, RepBudgetFigures Total);

public sealed record RepBudgetStoreRow(int Id, string Label, string? CardCode, RepBudgetFigures Figures);

public sealed record RepBudgetFigures(
    decimal? Budget,
    decimal? BudgetToDate,
    decimal ActualToDate,
    decimal ActualOnDay,
    decimal CreditedToDate,
    decimal? VarianceToDate,
    decimal? PercentToDate,
    decimal? VarianceToBudget,
    decimal? PercentOfBudget,
    decimal? RequiredPerDay,
    decimal ProjectedMonth,
    decimal LastMonthActual);

public sealed record RepBudgetSetup(DateTime Month, int DaysInMonth, List<RepBudgetSetupChain> Chains, List<RepBudgetRepOption> Reps, bool CustomersAvailable);

public sealed record RepBudgetSetupChain(
    int Id, string Name, Guid? RepUserId, string? RepName, int SortOrder, bool IsActive, List<RepBudgetSetupStore> Stores, string? UpdatedByName, DateTime? UpdatedAtUtc);

public sealed record RepBudgetSetupStore(int Id, string Label, string? CardCode, string? CardName, int SortOrder, bool IsActive, decimal? Budget, decimal? PreviousBudget);

public sealed record RepBudgetRepOption(Guid UserId, string Name, string Role, string? Email);

public sealed record RepBudgetCustomer(string CardCode, string CardName);

public sealed record RepBudgetCustomerCandidate(string CardCode, string CardName, decimal Score, decimal Rank);

public sealed record RepBudgetWorkbookImport(
    string SheetName, int? ChainId, string ChainName, string BudgetHeading, string? ActualHeading, List<RepBudgetWorkbookRow> Rows, bool CustomersAvailable);

public sealed record RepBudgetWorkbookRow(
    int SheetRow, string Label, decimal? Budget, decimal? SheetActual, int? StoreId, string? CardCode, string? CardName, string Match, List<RepBudgetCustomerCandidate> Candidates);

public sealed record RepBudgetStoreInput(int? Id, string Label, string? CardCode, decimal? Budget);

public sealed record RepBudgetEmailSchedule(bool Enabled, bool SendToReps, List<string> Recipients, DateTime? LastSentFor, string? UpdatedBy, DateTime? UpdatedAtUtc);

public sealed record RepBudgetEmailResult(DateTime AsOf, List<string> Sent, List<string> Failed, bool Skipped, string? Reason);

// ── Requests ─────────────────────────────────────────────────────────────────────────────

public sealed record GetRepBudgetReportQuery(DateTime Date) : IRequest<ErrorOr<RepBudgetReport>>;

public sealed record GetRepBudgetWorkbookQuery(DateTime Date) : IRequest<ErrorOr<byte[]>>;

public sealed record GetRepBudgetEmailPreviewQuery(DateTime Date) : IRequest<ErrorOr<string>>;

public sealed record GetRepBudgetSetupQuery(DateTime Month) : IRequest<ErrorOr<RepBudgetSetup>>;

public sealed record GetRepBudgetCustomersQuery : IRequest<ErrorOr<List<RepBudgetCustomer>>>;

public sealed record SaveRepBudgetChainCommand(int? ChainId, string Name, Guid? RepUserId, bool IsActive, DateTime Month, List<RepBudgetStoreInput> Stores)
    : IRequest<ErrorOr<RepBudgetSetup>>;

public sealed record ReadRepBudgetWorkbookCommand(string FileName, byte[] Content, DateTime Month, int? ChainId) : IRequest<ErrorOr<RepBudgetWorkbookImport>>;

public sealed record GetRepBudgetEmailScheduleQuery : IRequest<ErrorOr<RepBudgetEmailSchedule>>;

public sealed record UpdateRepBudgetEmailScheduleCommand(bool Enabled, bool SendToReps, List<string> Recipients) : IRequest<ErrorOr<RepBudgetEmailSchedule>>;

public sealed record SendRepBudgetEmailCommand(DateTime? AsOf, List<string>? Recipients) : IRequest<ErrorOr<RepBudgetEmailResult>>;

/// <summary>Every rep budget call, each a thin pass to the API.</summary>
public sealed class RepBudgetHandlers(HttpClient httpClient, ILogger<RepBudgetHandlers> logger) :
    IRequestHandler<GetRepBudgetReportQuery, ErrorOr<RepBudgetReport>>,
    IRequestHandler<GetRepBudgetWorkbookQuery, ErrorOr<byte[]>>,
    IRequestHandler<GetRepBudgetEmailPreviewQuery, ErrorOr<string>>,
    IRequestHandler<GetRepBudgetSetupQuery, ErrorOr<RepBudgetSetup>>,
    IRequestHandler<GetRepBudgetCustomersQuery, ErrorOr<List<RepBudgetCustomer>>>,
    IRequestHandler<SaveRepBudgetChainCommand, ErrorOr<RepBudgetSetup>>,
    IRequestHandler<ReadRepBudgetWorkbookCommand, ErrorOr<RepBudgetWorkbookImport>>,
    IRequestHandler<GetRepBudgetEmailScheduleQuery, ErrorOr<RepBudgetEmailSchedule>>,
    IRequestHandler<UpdateRepBudgetEmailScheduleCommand, ErrorOr<RepBudgetEmailSchedule>>,
    IRequestHandler<SendRepBudgetEmailCommand, ErrorOr<RepBudgetEmailResult>>
{
    public Task<ErrorOr<RepBudgetReport>> Handle(GetRepBudgetReportQuery request, CancellationToken cancellationToken) =>
        Send<RepBudgetReport>(HttpMethod.Get, $"{RepBudgetApi.Base}/report?date={RepBudgetApi.Day(request.Date)}", null, "read the rep budgets", cancellationToken);

    public Task<ErrorOr<byte[]>> Handle(GetRepBudgetWorkbookQuery request, CancellationToken cancellationToken) =>
        Send<byte[]>(HttpMethod.Get, $"{RepBudgetApi.Base}/report/workbook?date={RepBudgetApi.Day(request.Date)}", null, "build the rep budget workbook", cancellationToken);

    public async Task<ErrorOr<string>> Handle(GetRepBudgetEmailPreviewQuery request, CancellationToken cancellationToken)
    {
        var bytes = await Send<byte[]>(HttpMethod.Get, $"{RepBudgetApi.Base}/email-preview?date={RepBudgetApi.Day(request.Date)}", null, "build the budget email", cancellationToken);
        return bytes.IsError ? bytes.Errors : Encoding.UTF8.GetString(bytes.Value);
    }

    public Task<ErrorOr<RepBudgetSetup>> Handle(GetRepBudgetSetupQuery request, CancellationToken cancellationToken) =>
        Send<RepBudgetSetup>(HttpMethod.Get, $"{RepBudgetApi.Base}/setup?month={RepBudgetApi.Day(request.Month)}", null, "read the budgets", cancellationToken);

    public Task<ErrorOr<List<RepBudgetCustomer>>> Handle(GetRepBudgetCustomersQuery request, CancellationToken cancellationToken) =>
        Send<List<RepBudgetCustomer>>(HttpMethod.Get, $"{RepBudgetApi.Base}/customers", null, "read SAP's customers", cancellationToken);

    public Task<ErrorOr<RepBudgetSetup>> Handle(SaveRepBudgetChainCommand request, CancellationToken cancellationToken) =>
        Send<RepBudgetSetup>(HttpMethod.Put, $"{RepBudgetApi.Base}/chains",
            new { request.ChainId, request.Name, request.RepUserId, request.IsActive, request.Month, request.Stores },
            "save the chain's budgets", cancellationToken);

    public Task<ErrorOr<RepBudgetWorkbookImport>> Handle(ReadRepBudgetWorkbookCommand request, CancellationToken cancellationToken) =>
        Send<RepBudgetWorkbookImport>(HttpMethod.Post, $"{RepBudgetApi.Base}/workbook",
            new { request.FileName, ContentBase64 = Convert.ToBase64String(request.Content), request.Month, request.ChainId },
            "read the budget workbook", cancellationToken);

    public Task<ErrorOr<RepBudgetEmailSchedule>> Handle(GetRepBudgetEmailScheduleQuery request, CancellationToken cancellationToken) =>
        Send<RepBudgetEmailSchedule>(HttpMethod.Get, $"{RepBudgetApi.Base}/email-schedule", null, "read the budget email settings", cancellationToken);

    public Task<ErrorOr<RepBudgetEmailSchedule>> Handle(UpdateRepBudgetEmailScheduleCommand request, CancellationToken cancellationToken) =>
        Send<RepBudgetEmailSchedule>(HttpMethod.Put, $"{RepBudgetApi.Base}/email-schedule",
            new { request.Enabled, request.SendToReps, request.Recipients }, "save the budget email settings", cancellationToken);

    public Task<ErrorOr<RepBudgetEmailResult>> Handle(SendRepBudgetEmailCommand request, CancellationToken cancellationToken) =>
        Send<RepBudgetEmailResult>(HttpMethod.Post, $"{RepBudgetApi.Base}/email",
            new { request.AsOf, request.Recipients }, "send the budget email", cancellationToken);

    private Task<ErrorOr<T>> Send<T>(HttpMethod method, string url, object? body, string what, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<T>(httpClient, logger, method, url, body, what, cancellationToken);
}
