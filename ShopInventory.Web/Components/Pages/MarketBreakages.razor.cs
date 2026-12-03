using System.Globalization;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;
using ShopInventory.Web.Features.MarketBreakages.Commands.ConfirmMarketBreakage;
using ShopInventory.Web.Features.MarketBreakages.Commands.RejectMarketBreakage;
using ShopInventory.Web.Features.MarketBreakages.Queries.ExportMarketBreakages;
using ShopInventory.Web.Features.MarketBreakages.Queries.GetMarketBreakage;
using ShopInventory.Web.Features.MarketBreakages.Queries.GetMarketBreakageStock;
using ShopInventory.Web.Features.MarketBreakages.Queries.GetMarketBreakages;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>
/// Stock broken in transit that van reps report, and the one thing the office does with a report:
/// count what came off the van and confirm it into a transfer to returns, or reject it.
/// </summary>
/// <remarks>
/// Every line starts uncounted and has to be counted — typed, stepped, or filled from what the rep
/// reported — before the report can move, so a transfer is never the rep's figures by default. A
/// count that differs from the report needs a remark, because the rep sees it. Every action reloads
/// the report and the list from the API rather than patching what is on screen, and a decided report
/// hands the drawer to the next one in the queue.
/// <para>
/// A product that came off the van but is not on the report is added to the count, not to the report:
/// it sits on screen like a typed count until the confirm, which saves it and moves it in the same
/// transfer. Closing the drawer forgets it, as it forgets the counts, and a reject never sees it.
/// </para>
/// </remarks>
public partial class MarketBreakages : IDisposable
{
    private const int PageSize = 25;

    /// <summary>How long the typing rests before the list is asked again.</summary>
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// The tabs across the top. "Needs you" holds the three open states — to count, failed and
    /// stranded — because each is the office's to finish; the API orders it failed first, then oldest.
    /// </summary>
    private static readonly (string Value, string Label)[] Tabs =
    [
        (MarketBreakageStatus.Open, "Needs you"),
        (MarketBreakageStatus.Transferred, "Transferred"),
        (MarketBreakageStatus.Rejected, "Rejected"),
        (string.Empty, "All")
    ];

    /// <summary>An open report this many days old is drawn in the warning hue in the queue.</summary>
    private const int OverdueDays = 5;

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private IMasterDataCacheService MasterData { get; set; } = default!;
    [Inject] private ILogger<MarketBreakages> Logger { get; set; } = default!;

    /// <summary>Offered first when a product is added, after whatever reasons the report itself gives.</summary>
    private static readonly string[] CommonReasons = ["Broken", "Expired", "Damaged"];

    private readonly CancellationTokenSource disposal = new();

    private List<MarketBreakageSummaryDto> reports = [];
    private Dictionary<string, int> statusCounts = [];
    private int totalCount;
    private int currentPage = 1;
    private bool isLoading = true;
    private string? errorMessage;

    private string statusFilter = MarketBreakageStatus.Open;
    private string? searchText;
    private int searchVersion;

    private int? detailId;
    private MarketBreakageDetailDto? detail;
    private bool isLoadingDetail;
    private string? detailError;
    private string? decisionRemarks;

    /// <summary>Whether the drawer is showing <see cref="detailId"/>.</summary>
    private bool drawerOpen;
    private ElementReference drawerElement;
    private bool focusDrawer;

    /// <summary>
    /// The office's count per line id. A line with no entry has not been counted yet; it is seeded only
    /// from a count the office already confirmed, as on a failed transfer.
    /// </summary>
    private readonly Dictionary<int, decimal> counts = [];

    /// <summary>
    /// Products the office found on the van that the rep did not report, not yet sent. Their ids are
    /// negative, so they share <see cref="counts"/> with the report's own lines without colliding;
    /// <see cref="MarketBreakageLineDto.AddedByName"/> is empty until the confirm saves them.
    /// </summary>
    private readonly List<MarketBreakageLineDto> addedLines = [];
    private int nextAddedId = -1;

    /// <summary>The product list, read once from the master-data cache when a report can first be counted.</summary>
    private List<ProductDto>? products;
    private bool isLoadingProducts;
    private string? productsError;

    /// <summary>What the add picker offers: every product the count does not already hold.</summary>
    private List<NocturnePickerOption> addOptions = [];
    private List<NocturneSelectOption<string>> reasonOptions = [];
    private string? addPickerValue;
    private string? addReason;

    /// <summary>
    /// What the open report's van holds of each item on it, live from SAP. Read only for a report the
    /// office can still confirm: a decided one's stock has moved or never will, and the van's figure
    /// today says nothing about it.
    /// </summary>
    private MarketBreakageStockDto? vanStock;
    private bool isLoadingStock;
    private string? stockError;

    /// <summary>Bumped by every read and every report change, so a slow read never lands on another report.</summary>
    private int stockVersion;

    private bool isSubmitting;
    private string? submittingAction;
    private bool rejectNeedsReason;

    /// <summary>The file being built, if any. One at a time: both buttons wait on it.</summary>
    private MarketBreakageExportFormat? exporting;

    private bool CanExport => exporting is null && !isLoading && totalCount > 0;

    private int TotalPages => Math.Max(1, (int)Math.Ceiling(totalCount / (double)PageSize));

    private bool CanConfirm => detail is not null && MarketBreakageStatus.MayConfirm(detail.Status);

    private bool CanReject => detail is not null && MarketBreakageStatus.MayReject(detail.Status);

    /// <summary>The report's lines and, while it can still be counted, the products the office added.</summary>
    private IReadOnlyList<MarketBreakageLineDto> Lines
        => detail is null ? [] : addedLines.Count == 0 ? detail.Lines : [.. detail.Lines, .. addedLines];

    private int CountedLines => Lines.Count(line => CountedFor(line) is not null);

    private bool AllCounted => detail is not null && CountedLines == Lines.Count;

    private decimal CountedTotal => Lines.Sum(line => CountedFor(line) ?? 0m);

    private decimal ReportedTotal => detail?.Lines.Sum(line => line.ReportedQuantity) ?? 0m;

    /// <summary>Counted less reported, for the whole report.</summary>
    private decimal TotalDiff => CountedTotal - ReportedTotal;

    /// <summary>
    /// Whether any line was counted other than reported. Per line, not the total, so a short line and
    /// an over line that cancel out still need saying.
    /// </summary>
    private bool CountDiffers => Lines.Any(line => CountedFor(line) is decimal counted && counted != line.ReportedQuantity);

    private bool HasRemark => !string.IsNullOrWhiteSpace(decisionRemarks);

    /// <summary>A finished count that differs from the report, with nothing said about why.</summary>
    private bool RemarkMissing => CanConfirm && AllCounted && CountDiffers && !HasRemark;

    private bool CanSubmitCount => CanConfirm && AllCounted && !RemarkMissing && CountedTotal > 0;

    /// <summary>The mark beside the status badge: how far the count is, or where a decided report went.</summary>
    private string ProgressLabel
    {
        get
        {
            if (detail is null)
                return string.Empty;
            if (!CanConfirm)
            {
                return detail.Status switch
                {
                    MarketBreakageStatus.Transferred => detail.SapDocNum is int num ? $"SAP transfer #{num}" : "Moved in SAP",
                    MarketBreakageStatus.Rejected => "Back with the rep",
                    _ => "Count closed"
                };
            }

            return AllCounted
                ? $"All {LinesText(Lines.Count)} counted"
                : $"{CountedLines} of {Lines.Count} counted";
        }
    }

    private string ProgressFamily => detail is null
        ? "ops-fam-neutral"
        : !CanConfirm
            ? detail.Status == MarketBreakageStatus.Transferred ? "ops-fam-good" : "ops-fam-neutral"
            : AllCounted ? "ops-fam-good" : "ops-fam-warn";

    /// <summary>The drawer's figure: what moved once it has, else what the rep says came off the van.</summary>
    private decimal HeadlineUnits => detail?.Status == MarketBreakageStatus.Transferred ? CountedTotal : ReportedTotal;

    private string HeadlineNote
    {
        get
        {
            if (detail is null)
                return string.Empty;

            return detail.Status switch
            {
                MarketBreakageStatus.Transferred => $"moved to {ReturnsText} · {QuantityDisplay.Format(ReportedTotal)} reported",
                MarketBreakageStatus.Rejected => "reported · sent back to the rep",
                _ => $"reported off the van · {ProductsText(detail.Lines.Count)}"
            };
        }
    }

    private string TotalDiffLabel => DiffWords(TotalDiff);

    private string TotalDiffFamily => DiffFamily(TotalDiff);

    private string RemarkHint
    {
        get
        {
            if (rejectNeedsReason)
                return "Say why you are rejecting it — the rep needs the reason.";
            if (CanConfirm && AllCounted && CountDiffers)
            {
                var detailText = TotalDiff switch
                {
                    < 0 => $"your count is {QuantityDisplay.Format(-TotalDiff)} short",
                    > 0 => $"your count is {QuantityDisplay.Format(TotalDiff)} over",
                    _ => "your count differs from the rep's line by line"
                };
                return $"Required: {detailText}. The rep sees this.";
            }

            return CanReject
                ? "Optional to confirm, required to reject. The rep sees this."
                : "Optional. The rep sees this.";
        }
    }

    private string ConfirmLabel
    {
        get
        {
            if (detail is null)
                return string.Empty;
            if (!AllCounted)
                return $"Count {(Lines.Count - CountedLines == 1 ? "1 more line" : $"{Lines.Count - CountedLines} more lines")}";
            if (RemarkMissing)
                return "Add a remark to confirm";
            if (CountedTotal <= 0)
                return "Nothing to transfer — reject it";
            return detail.Status == MarketBreakageStatus.Pending
                ? $"Confirm & transfer {UnitsText(CountedTotal)}"
                : $"Retry transfer · {UnitsText(CountedTotal)}";
        }
    }

    private string DoneLabel
    {
        get
        {
            if (detail is null)
                return string.Empty;

            var who = detail.DecidedByName ?? "the office";
            if (detail.Status == MarketBreakageStatus.Transferred)
            {
                var transfer = detail.SapDocNum is int num ? $" as transfer #{num}" : "";
                var when = detail.TransferredAtUtc is DateTime at ? $", {FormatStamp(at)}" : "";
                return $"Moved to returns in SAP{transfer} by {who}{when}";
            }

            var decided = detail.DecidedAtUtc is DateTime decidedAt ? $", {FormatStamp(decidedAt)}" : "";
            return $"Sent back to the rep by {who}{decided}";
        }
    }

    private string ReturnsText => string.IsNullOrWhiteSpace(detail?.ReturnsWarehouseCode) ? "Returns" : detail.ReturnsWarehouseCode;

    private string StockReadAt => vanStock is null ? string.Empty : ToCat(vanStock.CheckedAtUtc).ToString("HH:mm", CultureInfo.InvariantCulture);

    private string VanText => string.IsNullOrWhiteSpace(detail?.VanWarehouseCode) ? "the van" : detail.VanWarehouseCode;

    /// <summary>The items the van holds less of than the count asks for, in line order.</summary>
    private List<string> ShortItems => detail is null || vanStock is null
        ? []
        : Lines
            .Select(line => line.ItemCode.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(code => NeedsMoreThanVanHolds(code))
            .ToList();

    private string ListTitle => Tabs.FirstOrDefault(tab => tab.Value == statusFilter).Label ?? "All reports";

    private string OrderNote => statusFilter == MarketBreakageStatus.Open
        ? "Failed transfers first, then oldest"
        : "Newest first";

    private int CurrentIndex => detailId is int id ? reports.FindIndex(report => report.Id == id) : -1;

    private int? PreviousId => CurrentIndex > 0 ? reports[CurrentIndex - 1].Id : null;

    private int? NextId => CurrentIndex >= 0 && CurrentIndex < reports.Count - 1 ? reports[CurrentIndex + 1].Id : null;

    private string RangeLabel
    {
        get
        {
            if (totalCount == 0)
                return "No reports";

            var first = ((currentPage - 1) * PageSize) + 1;
            var last = Math.Min(currentPage * PageSize, totalCount);
            return $"{first}–{last} of {totalCount:N0}";
        }
    }

    private string EmptyMessage => !string.IsNullOrWhiteSpace(searchText)
        ? "No reports match that search"
        : statusFilter switch
        {
            MarketBreakageStatus.Open => "Nothing is waiting on the office",
            MarketBreakageStatus.Transferred => "No reports have been transferred to returns yet",
            MarketBreakageStatus.Rejected => "No reports have been rejected",
            _ => "No van has reported any breakages yet"
        };

    protected override Task OnInitializedAsync() => LoadAsync();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!focusDrawer || !drawerOpen)
            return;

        focusDrawer = false;
        try
        {
            await drawerElement.FocusAsync();
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
            // The drawer closed again before this render reached the browser.
        }
    }

    private async Task LoadAsync()
    {
        isLoading = true;
        StateHasChanged();

        try
        {
            var result = await Mediator.Send(
                new GetMarketBreakagesQuery(statusFilter, searchText, currentPage, PageSize), disposal.Token);

            if (result.IsError)
            {
                errorMessage = result.FirstError.Description;
                reports = [];
                totalCount = 0;
                return;
            }

            reports = result.Value.Items;
            totalCount = result.Value.TotalCount;
            statusCounts = result.Value.StatusCounts;
            errorMessage = null;
        }
        catch (OperationCanceledException) when (disposal.IsCancellationRequested)
        {
        }
        finally
        {
            isLoading = false;
        }
    }

    /// <summary>
    /// The count each tab shows. "Needs you" adds the three open states, because a failed or stranded
    /// transfer is as much the office's to finish as a new report.
    /// </summary>
    private int? CountFor(string filter)
    {
        if (statusCounts.Count == 0)
            return null;

        return filter switch
        {
            MarketBreakageStatus.Open => statusCounts.GetValueOrDefault(MarketBreakageStatus.Pending)
                + statusCounts.GetValueOrDefault(MarketBreakageStatus.TransferFailed)
                + statusCounts.GetValueOrDefault(MarketBreakageStatus.Transferring),
            "" => statusCounts.Values.Sum(),
            _ => statusCounts.GetValueOrDefault(filter)
        };
    }

    private async Task RefreshAsync()
    {
        await LoadAsync();
        if (drawerOpen && detailId is int id)
            await LoadDetailAsync(id, keepCounts: true);
    }

    /// <summary>
    /// Downloads the reports the list holds now — this tab, this search, every page — as a workbook
    /// or a PDF.
    /// </summary>
    private async Task ExportAsync(MarketBreakageExportFormat format)
    {
        if (!CanExport)
            return;

        exporting = format;
        try
        {
            var result = await Mediator.Send(
                new ExportMarketBreakagesQuery(statusFilter, searchText, format), disposal.Token);
            if (result.IsError)
            {
                Snackbar.Add(result.FirstError.Description, Severity.Error);
                return;
            }

            var file = result.Value;
            await JS.InvokeVoidAsync("downloadFile", disposal.Token, file.FileName, file.ContentType, Convert.ToBase64String(file.Content));
        }
        catch (OperationCanceledException) when (disposal.IsCancellationRequested)
        {
        }
        catch (JSDisconnectedException)
        {
        }
        finally
        {
            exporting = null;
        }
    }

    /// <summary>
    /// Prints the open report's return slip from what the drawer already holds. An undecided report
    /// prints as a draft carrying the counts typed so far.
    /// </summary>
    private async Task PrintAsync()
    {
        if (detail is null)
            return;

        try
        {
            var html = MarketBreakageDocumentBuilder.Build(detail, IAuditService.ToCAT(DateTime.UtcNow), counts, addedLines);
            await JS.InvokeVoidAsync("printReportHtml", disposal.Token, html);
        }
        catch (OperationCanceledException) when (disposal.IsCancellationRequested)
        {
        }
        catch (JSDisconnectedException)
        {
        }
    }

    private async Task SetStatusFilterAsync(string value)
    {
        if (statusFilter == value)
            return;

        statusFilter = value;
        currentPage = 1;
        await LoadAsync();
    }

    private async Task OnSearchInputAsync(ChangeEventArgs args)
    {
        searchText = args.Value?.ToString();
        var version = ++searchVersion;

        try
        {
            await Task.Delay(SearchDebounce, disposal.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // A later keystroke has taken over; only the last one asks the API.
        if (version != searchVersion)
            return;

        currentPage = 1;
        await LoadAsync();
    }

    private async Task ClearSearchAsync()
    {
        searchText = null;
        searchVersion++;
        currentPage = 1;
        await LoadAsync();
    }

    private async Task PreviousPageAsync()
    {
        if (currentPage <= 1)
            return;

        currentPage--;
        await LoadAsync();
    }

    private async Task NextPageAsync()
    {
        if (currentPage >= TotalPages)
            return;

        currentPage++;
        await LoadAsync();
    }

    private async Task PickAsync(int id)
    {
        if (isSubmitting)
            return;

        if (!drawerOpen)
            focusDrawer = true;
        drawerOpen = true;

        if (detailId == id && detail is not null)
            return;

        await OpenAsync(id);
    }

    private void CloseDrawer()
    {
        if (!isSubmitting)
            drawerOpen = false;
    }

    private void OnDrawerKeyDown(KeyboardEventArgs args)
    {
        if (args.Key == "Escape")
            CloseDrawer();
    }

    private async Task OpenAsync(int id)
    {
        detailId = id;
        rejectNeedsReason = false;
        detail = null;
        detailError = null;
        decisionRemarks = null;
        counts.Clear();
        addedLines.Clear();
        addPickerValue = null;
        ClearStock();
        await LoadDetailAsync(id, keepCounts: false);
    }

    private async Task LoadDetailAsync(int id, bool keepCounts)
    {
        isLoadingDetail = true;
        StateHasChanged();

        try
        {
            var result = await Mediator.Send(new GetMarketBreakageQuery(id), disposal.Token);
            if (detailId != id)
                return; // Another report was opened while this one loaded.

            if (result.IsError)
            {
                detailError = result.FirstError.Description;
                return;
            }

            detail = result.Value;
            SeedCounts(keepCounts);
        }
        catch (OperationCanceledException) when (disposal.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (detailId == id)
                isLoadingDetail = false;
        }

        // After the report is on screen, so a slow SAP read never holds up the count. The product list
        // is a cache read, so it runs alongside rather than waiting behind SAP.
        if (detail?.Id == id && CanConfirm)
        {
            var productsRead = EnsureProductsAsync();
            await LoadStockAsync(id);
            await productsRead;
        }
        else
        {
            ClearStock();
        }
    }

    private void ClearStock()
    {
        stockVersion++;
        vanStock = null;
        stockError = null;
        isLoadingStock = false;
    }

    /// <summary>
    /// Reads the van's stock of the report's items from SAP. A re-read keeps the last figures on screen
    /// until the new ones arrive.
    /// </summary>
    private async Task LoadStockAsync(int id)
    {
        var version = ++stockVersion;
        isLoadingStock = true;
        stockError = null;
        StateHasChanged();

        try
        {
            var added = addedLines.Select(line => line.ItemCode).ToList();
            var result = await Mediator.Send(new GetMarketBreakageStockQuery(id, added.Count == 0 ? null : added), disposal.Token);
            if (version != stockVersion)
                return; // Another report was opened, or the read was asked again, while this one ran.

            if (result.IsError)
            {
                vanStock = null;
                stockError = result.FirstError.Description;
                return;
            }

            vanStock = result.Value;
        }
        catch (OperationCanceledException) when (disposal.IsCancellationRequested)
        {
        }
        finally
        {
            if (version == stockVersion)
                isLoadingStock = false;
        }
    }

    private Task RecheckStockAsync() => detail is null || isLoadingStock ? Task.CompletedTask : LoadStockAsync(detail.Id);

    /// <summary>The van's figures for an item; null until read, or when the report does not name it.</summary>
    private MarketBreakageItemStockDto? StockFor(string itemCode)
        => vanStock?.Items.FirstOrDefault(item => string.Equals(item.ItemCode, itemCode.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What the transfer would take of an item, over every line that names it: the count where a line
    /// has one, else what the rep reported. Per item, because the lines draw on the same stock.
    /// </summary>
    private decimal NeededFromVan(string itemCode)
        => Lines
            .Where(line => string.Equals(line.ItemCode.Trim(), itemCode.Trim(), StringComparison.OrdinalIgnoreCase))
            .Sum(line => CountedFor(line) ?? line.ReportedQuantity);

    /// <summary>Whether the van is known to hold less of an item than the transfer would take.</summary>
    private bool NeedsMoreThanVanHolds(string itemCode)
        => StockFor(itemCode)?.Available is decimal available && NeededFromVan(itemCode) > available;

    /// <summary>The hover on a van figure: SAP's own number, and what the tills hold back from it.</summary>
    private static string StockTitle(MarketBreakageItemStockDto stock)
    {
        if (stock.InStock is not decimal inStock)
            return "SAP did not answer";

        return stock.HeldByTills > 0
            ? $"SAP holds {QuantityDisplay.Format(inStock)}; {QuantityDisplay.Format(stock.HeldByTills)} are sold at a till and not yet in SAP, so they cannot move"
            : $"SAP holds {QuantityDisplay.Format(inStock)}";
    }

    /// <summary>
    /// What the office already confirmed, where it has; every other line starts uncounted. A count
    /// typed before a refresh is kept, so reloading to see a failure does not throw the work away, and
    /// so is a product the office added — unless the report now carries it, because a confirm SAP then
    /// refused saved it: it is the report's own line from there, with the count it was sent with.
    /// </summary>
    private void SeedCounts(bool keepCounts)
    {
        if (detail is null)
            return;

        if (!keepCounts)
        {
            counts.Clear();
            addedLines.Clear();
            addReason = DefaultReason();
        }

        if (!CanConfirm)
            addedLines.Clear();

        var onReport = detail.Lines.Select(line => line.ItemCode.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        addedLines.RemoveAll(line => onReport.Contains(line.ItemCode.Trim()));

        var ids = Lines.Select(line => line.Id).ToHashSet();
        foreach (var stale in counts.Keys.Where(key => !ids.Contains(key)).ToList())
            counts.Remove(stale);

        foreach (var line in detail.Lines)
        {
            if (!counts.ContainsKey(line.Id) && line.ConfirmedQuantity is decimal confirmed)
                counts[line.Id] = confirmed;
        }

        RebuildAddOptions();
    }

    /// <summary>
    /// The Counted column: the office's count while it can still change, else the stored one. Null is
    /// a line nobody has counted.
    /// </summary>
    private decimal? CountedFor(MarketBreakageLineDto line)
        => CanConfirm
            ? counts.TryGetValue(line.Id, out var value) ? value : null
            : line.ConfirmedQuantity;

    private string CountText(int lineId)
        => counts.TryGetValue(lineId, out var value) ? value.ToString("0.######", CultureInfo.InvariantCulture) : string.Empty;

    /// <summary>A cleared box makes the line uncounted again; anything unreadable or negative counts as zero.</summary>
    private void SetCount(int lineId, object? value)
    {
        var text = value?.ToString()?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            counts.Remove(lineId);
            return;
        }

        counts[lineId] = decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : 0m;
    }

    /// <summary>
    /// The stepper beside the count box. On an uncounted line plus takes the reported figure and minus
    /// one below it; after that, one unit at a time and never below zero. An added line has nothing
    /// reported, so plus starts it at one.
    /// </summary>
    private void StepCount(MarketBreakageLineDto line, decimal delta)
    {
        var start = counts.TryGetValue(line.Id, out var current)
            ? current
            : line.ReportedQuantity > 0 ? line.ReportedQuantity - (delta > 0 ? delta : 0m) : 0m;
        counts[line.Id] = Math.Max(0m, start + delta);
    }

    /// <summary>
    /// Fills the rep's uncounted lines with what they reported. Not an added line: nothing was reported
    /// of it, and a zero there would drop the product the office just added without a word.
    /// </summary>
    private void FillRestWithReported()
    {
        if (detail is null)
            return;

        foreach (var line in detail.Lines)
            counts.TryAdd(line.Id, line.ReportedQuantity);
    }

    /// <summary>A line the office added — still on screen, or saved by an earlier confirm.</summary>
    private static bool IsAdded(MarketBreakageLineDto line) => line.AddedByName is not null;

    /// <summary>An added line not yet sent, which can still be taken out of the count.</summary>
    private static bool IsUnsent(MarketBreakageLineDto line) => line.Id < 0;

    private static string AddedTitle(MarketBreakageLineDto line)
        => IsUnsent(line)
            ? "Not on the rep's report. Saved to it when you confirm."
            : string.IsNullOrWhiteSpace(line.AddedByName)
                ? "Not on the rep's report; added by the office"
                : $"Not on the rep's report; added by {line.AddedByName}";

    /// <summary>Reads the product list for the add picker, once per page.</summary>
    private async Task EnsureProductsAsync()
    {
        if (products is not null || isLoadingProducts)
            return;

        isLoadingProducts = true;
        productsError = null;
        StateHasChanged();

        try
        {
            products = await MasterData.GetProductsAsync(cancellationToken: disposal.Token);
        }
        catch (OperationCanceledException) when (disposal.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Could not load the product list for adding a market breakage line");
            productsError = "The product list could not be loaded.";
        }
        finally
        {
            isLoadingProducts = false;
        }

        RebuildAddOptions();
    }

    /// <summary>
    /// The add picker's rows, less every product the count already holds — more of one of those is a
    /// higher count on its own line, which the API insists on too — and the reasons offered with it.
    /// </summary>
    private void RebuildAddOptions()
    {
        if (detail is null || !CanConfirm)
        {
            addOptions = [];
            reasonOptions = [];
            return;
        }

        var taken = Lines.Select(line => line.ItemCode.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        addOptions = (products ?? [])
            .Where(product => !string.IsNullOrWhiteSpace(product.ItemCode) && !taken.Contains(product.ItemCode.Trim()))
            .DistinctBy(product => product.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(product => product.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(product => new NocturnePickerOption(
                product.ItemCode!.Trim(),
                string.IsNullOrWhiteSpace(product.ItemName) ? product.ItemCode!.Trim() : product.ItemName.Trim(),
                string.IsNullOrWhiteSpace(product.UoM) ? null : product.UoM.Trim()))
            .ToList();

        reasonOptions =
        [
            new(string.Empty, "No reason", "neutral") { IsUnset = true, RuleAfter = true },
            .. detail.Lines
                .Select(line => line.Reason?.Trim())
                .Concat(CommonReasons)
                .Where(reason => !string.IsNullOrWhiteSpace(reason))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(reason => new NocturneSelectOption<string>(reason!, reason!))
        ];
    }

    /// <summary>The reason most of the rep's lines give, so an added product usually needs no change.</summary>
    private string DefaultReason()
        => detail?.Lines
            .Select(line => line.Reason?.Trim())
            .Where(reason => !string.IsNullOrWhiteSpace(reason))
            .GroupBy(reason => reason!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Key)
            .FirstOrDefault()
            ?? CommonReasons[0];

    /// <summary>
    /// Puts a product the rep did not report into the count, uncounted like every other line until the
    /// office counts it, and reads the van's stock of it so a short count shows before the confirm.
    /// </summary>
    private async Task AddProductAsync(string? itemCode)
    {
        addPickerValue = null;
        if (detail is null || !CanConfirm || isSubmitting || string.IsNullOrWhiteSpace(itemCode))
            return;

        var code = itemCode.Trim();
        if (Lines.Any(line => string.Equals(line.ItemCode.Trim(), code, StringComparison.OrdinalIgnoreCase)))
            return;

        var product = products?.FirstOrDefault(item => string.Equals(item.ItemCode?.Trim(), code, StringComparison.OrdinalIgnoreCase));
        addedLines.Add(new MarketBreakageLineDto
        {
            Id = nextAddedId--,
            LineNum = Lines.Select(line => line.LineNum).DefaultIfEmpty(-1).Max() + 1,
            ItemCode = code,
            ItemDescription = string.IsNullOrWhiteSpace(product?.ItemName) ? null : product.ItemName.Trim(),
            Reason = string.IsNullOrWhiteSpace(addReason) ? null : addReason.Trim(),
            ReportedQuantity = 0m,
            AddedByName = string.Empty
        });

        RebuildAddOptions();
        await LoadStockAsync(detail.Id);
    }

    private void RemoveAdded(MarketBreakageLineDto line)
    {
        if (isSubmitting || !IsUnsent(line))
            return;

        addedLines.Remove(line);
        counts.Remove(line.Id);
        RebuildAddOptions();
    }

    private void ClearRejectHint() => rejectNeedsReason = false;

    private async Task ConfirmAsync()
    {
        if (detail is null || isSubmitting || !CanSubmitCount)
            return;

        var id = detail.Id;
        isSubmitting = true;
        submittingAction = "confirm";
        detailError = null;
        var transferred = false;

        try
        {
            // Not the page's token: once sent, the transfer is SAP's to finish, and closing the tab
            // must not be what decides whether the office learns the outcome.
            var result = await Mediator.Send(new ConfirmMarketBreakageCommand(
                id,
                detail.Lines.Select(line => new ConfirmMarketBreakageLineDto
                {
                    LineId = line.Id,
                    ConfirmedQuantity = counts.GetValueOrDefault(line.Id)
                }).ToList(),
                decisionRemarks,
                // An added product counted at zero never came off the van after all, so it is not sent.
                addedLines
                    .Where(line => counts.GetValueOrDefault(line.Id) > 0)
                    .Select(line => new AddMarketBreakageLineDto
                    {
                        ItemCode = line.ItemCode,
                        ItemDescription = line.ItemDescription,
                        Reason = line.Reason,
                        ConfirmedQuantity = counts[line.Id]
                    })
                    .ToList()));

            if (result.IsError)
            {
                detailError = result.FirstError.Description;
            }
            else
            {
                Snackbar.Add(result.Value.Message, Severity.Success);
                transferred = true;
            }
        }
        finally
        {
            isSubmitting = false;
            submittingAction = null;
        }

        await AfterDecisionAsync(id, decided: transferred);
    }

    private async Task RejectAsync()
    {
        if (detail is null || isSubmitting)
            return;

        if (string.IsNullOrWhiteSpace(decisionRemarks))
        {
            rejectNeedsReason = true;
            return;
        }

        var id = detail.Id;
        isSubmitting = true;
        submittingAction = "reject";
        detailError = null;
        var rejected = false;

        try
        {
            var result = await Mediator.Send(new RejectMarketBreakageCommand(id, decisionRemarks));
            if (result.IsError)
            {
                detailError = result.FirstError.Description;
            }
            else
            {
                Snackbar.Add(result.Value.Message, Severity.Info);
                rejected = true;
            }
        }
        finally
        {
            isSubmitting = false;
            submittingAction = null;
        }

        await AfterDecisionAsync(id, decided: rejected);
    }

    /// <summary>
    /// Reloads the list after a confirm or reject. A decided report that has left this tab hands the
    /// drawer to whichever report took its place — the next one to work in "Needs you" — and the drawer
    /// closes when the tab is empty. A failure, or a report still in the tab, stays open and reloads.
    /// </summary>
    private async Task AfterDecisionAsync(int id, bool decided)
    {
        var index = CurrentIndex;
        var attemptBefore = detail?.LastAttemptedAtUtc;
        await LoadAsync();

        if (detailId != id)
            return;

        if (!decided || reports.Any(report => report.Id == id))
        {
            await LoadDetailAsync(id, keepCounts: !decided);
            if (decided)
                decisionRemarks = null;

            // A transfer SAP refused is recorded on the report, and its banner already says why.
            if (!decided && detail?.Status == MarketBreakageStatus.TransferFailed
                && detail.LastAttemptedAtUtc != attemptBefore && !string.IsNullOrWhiteSpace(detail.LastError))
                detailError = null;
            return;
        }

        if (reports.Count == 0)
        {
            drawerOpen = false;
            detailId = null;
            detail = null;
            return;
        }

        await OpenAsync(reports[Math.Clamp(index, 0, reports.Count - 1)].Id);
    }

    private static string StatusModifier(string status) => status switch
    {
        MarketBreakageStatus.Pending => "is-accent",
        MarketBreakageStatus.Transferring => "is-info",
        MarketBreakageStatus.Transferred => "is-good",
        MarketBreakageStatus.TransferFailed => "is-bad",
        _ => "is-neutral"
    };

    /// <summary>The queue's word for a status: a pending report is one the office has to count.</summary>
    private static string StatusLabel(string status)
        => status == MarketBreakageStatus.Pending ? "To count" : MarketBreakageStatus.Describe(status);

    private static string SummaryModifier(string status) => status switch
    {
        MarketBreakageStatus.TransferFailed => "is-bad",
        MarketBreakageStatus.Transferring => "is-info",
        _ => ""
    };

    /// <summary>The line under the product: the status, then the reasons the rep gave.</summary>
    private static string RowSummary(MarketBreakageSummaryDto report)
    {
        if (report.Status == MarketBreakageStatus.TransferFailed)
            return "Transfer failed";
        if (report.Status == MarketBreakageStatus.Transferring)
            return "Transfer not finished";

        var reasons = report.Reasons.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return reasons.Count == 0 ? StatusLabel(report.Status) : $"{StatusLabel(report.Status)} · {string.Join(", ", reasons)}";
    }

    private static bool IsOverdue(MarketBreakageSummaryDto report)
        => MarketBreakageStatus.MayConfirm(report.Status) && DaysWaiting(report.CapturedAtUtc) >= OverdueDays;

    /// <summary>How long an open report has waited; a decided one waits on nobody.</summary>
    private static string WaitingText(MarketBreakageSummaryDto report)
    {
        if (!MarketBreakageStatus.MayConfirm(report.Status))
            return "—";

        var days = DaysWaiting(report.CapturedAtUtc);
        return days switch
        {
            0 => "Today",
            1 => "1 day",
            _ => $"{days} days"
        };
    }

    /// <summary>Calendar days in Harare between the report and today.</summary>
    private static int DaysWaiting(DateTime capturedUtc)
        => Math.Max(0, (ToCat(DateTime.UtcNow).Date - ToCat(capturedUtc).Date).Days);

    private static string AgeLong(DateTime capturedUtc) => DaysWaiting(capturedUtc) switch
    {
        0 => "today",
        1 => "yesterday",
        var days => $"{days} days ago"
    };

    /// <summary>
    /// A badge's family for a report's status, in operations.css's names: the office's work in accent,
    /// a move under way in info, a move made in good, a failed one in bad.
    /// </summary>
    private static string StatusFamily(string status) => status switch
    {
        MarketBreakageStatus.Pending => "ops-fam-accent",
        MarketBreakageStatus.Transferring => "ops-fam-info",
        MarketBreakageStatus.Transferred => "ops-fam-good",
        MarketBreakageStatus.TransferFailed => "ops-fam-bad",
        _ => "ops-fam-neutral"
    };

    private static string DiffLabel(decimal? counted, decimal reported)
        => counted is decimal value ? (value == reported ? "Matches" : DiffWords(value - reported)) : "To count";

    private static string DiffFamily(decimal? counted, decimal reported)
        => counted is decimal value ? DiffFamily(value - reported) : "ops-fam-neutral";

    /// <summary>Short in warn and over in info, so the two differ in lightness as well as hue.</summary>
    private static string DiffFamily(decimal diff) => diff switch
    {
        0 => "ops-fam-good",
        < 0 => "ops-fam-warn",
        _ => "ops-fam-info"
    };

    /// <summary>A difference in words: the word carries the direction, so the figure carries no sign.</summary>
    private static string DiffWords(decimal diff) => diff switch
    {
        > 0 => $"{QuantityDisplay.Format(diff)} over",
        < 0 => $"{QuantityDisplay.Format(-diff)} short",
        _ => "None"
    };

    private static string UnitsText(decimal units) => units == 1 ? "1 unit" : $"{QuantityDisplay.Format(units)} units";

    private static string ProductsText(int count) => count == 1 ? "1 product" : $"{count} products";

    private static string LinesText(int count) => count == 1 ? "1 line" : $"{count} lines";

    private static string FormatStamp(DateTime utc) => ToCat(utc).ToString("dd MMM yyyy, HH:mm", CultureInfo.InvariantCulture);

    private static DateTime ToCat(DateTime utc) => IAuditService.ToCAT(
        utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    public void Dispose()
    {
        disposal.Cancel();
        disposal.Dispose();
    }
}
